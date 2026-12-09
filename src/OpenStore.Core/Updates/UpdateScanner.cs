using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Inventory;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.Core.Updates;

public sealed record AppUpdate(InstalledApp App, string CurrentVersion, string LatestVersion, string ReleaseNotes, string? ReleaseNotesUrl, PackageSourceKind Source)
{
    public bool IsMajor => MajorPart(LatestVersion) != MajorPart(CurrentVersion);

    public string Name => App.Name;
    public string Publisher => App.Publisher;
    public string SourceLabel => App.SourceLabel;
    public string VersionTransition => $"{CurrentVersion} → {LatestVersion}";
    public string VersionKind => IsMajor ? "Major update" : "Update";
    public string ReleaseNotesDisplay => string.IsNullOrWhiteSpace(ReleaseNotes) ? "No release notes were published for this version." : ReleaseNotes;

    private static string MajorPart(string version) =>
        version.Split('.', '-', '+')[0];
}

/// <summary>
/// Detects available updates for installed software. Winget reports upgrades directly and is
/// authoritative; other managers are compared with the version the source publishes.
/// </summary>
public sealed class UpdateScanner
{
    private readonly InstalledAppScanner _scanner;
    private readonly Services.PackageCatalog _catalog;
    private readonly Services.SettingsService _settings;
    private readonly ProcessRunner _runner;
    private readonly ILogger<UpdateScanner> _logger;

    public UpdateScanner(InstalledAppScanner scanner, Services.PackageCatalog catalog, Services.SettingsService settings, ProcessRunner runner, ILogger<UpdateScanner> logger)
    {
        _scanner = scanner;
        _catalog = catalog;
        _settings = settings;
        _runner = runner;
        _logger = logger;
    }

    public async Task<IReadOnlyList<AppUpdate>> ScanAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var updates = new Dictionary<string, AppUpdate>(StringComparer.OrdinalIgnoreCase);

        // WinGet's own upgrade list is the most accurate signal for winget-managed apps.
        if (_settings.Current.EnableWinGet)
        {
            progress?.Report("Asking WinGet for available upgrades...");
            foreach (var update in await ScanWinGetAsync(ct).ConfigureAwait(false))
            {
                updates[update.App.Id] = update;
            }
        }

        progress?.Report("Checking other package managers...");
        var installed = await _scanner.ScanAsync(includePackageManagers: true, null, ct).ConfigureAwait(false);

        foreach (var app in installed)
        {
            if (updates.ContainsKey(app.Id)) continue;
            if (string.IsNullOrWhiteSpace(app.PackageId)) continue;

            switch (app.Source)
            {
                case InstalledSourceKind.Chocolatey when _settings.Current.EnableChocolatey:
                {
                    var source = _catalog.GetSource(PackageSourceKind.Chocolatey);
                    var details = source is null ? null : await SafeDetailsAsync(PackageSourceKind.Chocolatey, app.PackageId, ct).ConfigureAwait(false);
                    if (details is not null && PackageMetadata.IsNewer(details.Version, app.Version))
                    {
                        updates[app.Id] = Build(app, details.Version, details.ReleaseNotes, details.ReleaseNotesUrl, PackageSourceKind.Chocolatey);
                    }
                    break;
                }
                case InstalledSourceKind.Scoop when _settings.Current.EnableScoop:
                {
                    var details = await SafeDetailsAsync(PackageSourceKind.Scoop, app.PackageId, ct).ConfigureAwait(false);
                    if (details is not null && PackageMetadata.IsNewer(details.Version, app.Version))
                    {
                        updates[app.Id] = Build(app, details.Version, details.ReleaseNotes, details.ReleaseNotesUrl, PackageSourceKind.Scoop);
                    }
                    break;
                }
                case InstalledSourceKind.Registry or InstalledSourceKind.MicrosoftStore:
                {
                    // Registry apps are matched by product id against the winget catalog; only
                    // report an update when a package id matches exactly.
                    var match = await SafeDetailsAsync(PackageSourceKind.WinGet, app.PackageId, ct).ConfigureAwait(false);
                    if (match is not null && PackageMetadata.IsNewer(match.Version, app.Version))
                    {
                        updates[app.Id] = Build(app, match.Version, match.ReleaseNotes, match.ReleaseNotesUrl, PackageSourceKind.WinGet);
                    }
                    break;
                }
            }
        }

        var ignored = new HashSet<string>(_settings.Current.IgnoredUpdates, StringComparer.OrdinalIgnoreCase);
        return updates.Values
            .Where(u => !ignored.Contains(IgnoreKey(u)))
            .OrderByDescending(u => u.IsMajor)
            .ThenBy(u => u.App.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static string IgnoreKey(AppUpdate update) => $"{update.Source}:{update.App.PackageId ?? update.App.Id}".ToLowerInvariant();

    private AppUpdate Build(InstalledApp app, string latest, string? notes, string? notesUrl, PackageSourceKind source) =>
        new(app, app.Version, latest, notes ?? string.Empty, notesUrl, source);

    private async Task<Package?> SafeDetailsAsync(PackageSourceKind kind, string packageId, CancellationToken ct)
    {
        try
        {
            return await _catalog.GetDetailsAsync(kind, packageId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Update check failed for {Source}:{Id}", kind, packageId);
            return null;
        }
    }

    private async Task<IReadOnlyList<AppUpdate>> ScanWinGetAsync(CancellationToken ct)
    {
        var output = await _runner.RunAsync("winget.exe",
            ["upgrade", "--accept-source-agreements", "--disable-interactivity"],
            TimeSpan.FromMinutes(3), "winget-upgrade-scan", ct).ConfigureAwait(false);
        if (!output.Success && output.ExitCode is not (0 or -1978335189)) return [];

        var results = new List<AppUpdate>();
        foreach (var row in TerminalText.ParseTable(output.StandardOutput))
        {
            if (row.Length < 5) continue;
            var name = row[0];
            var id = row[1];
            var current = NormalizeVersion(row[2]);
            var available = NormalizeVersion(row[3]);
            var source = row[4];
            if (string.IsNullOrWhiteSpace(id) || id.StartsWith("ARP", StringComparison.OrdinalIgnoreCase) || id.StartsWith("MSIX", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(available) || !PackageMetadata.IsNewer(available, current)) continue;

            var isStore = id.Length == 12 && !id.Contains('.');
            var app = new InstalledApp
            {
                Id = isStore ? $"store:{id.ToLowerInvariant()}" : $"winget:{id.ToLowerInvariant()}",
                Name = name,
                Version = current,
                LatestVersion = available,
                PackageId = id,
                Source = isStore ? InstalledSourceKind.MicrosoftStore : InstalledSourceKind.WinGet,
                UpdateAvailable = true,
            };
            results.Add(new AppUpdate(app, current, available, string.Empty, null, isStore ? PackageSourceKind.MicrosoftStore : PackageSourceKind.WinGet));
        }
        return results;
    }

    /// <summary>Fills release notes for an update right before it is shown or applied.</summary>
    public async Task<AppUpdate> EnrichAsync(AppUpdate update, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(update.ReleaseNotes)) return update;
        var details = await SafeDetailsAsync(update.Source, update.App.PackageId ?? string.Empty, ct).ConfigureAwait(false);
        if (details is null) return update;
        return update with
        {
            ReleaseNotes = details.ReleaseNotes ?? details.ShortDescription,
            ReleaseNotesUrl = details.ReleaseNotesUrl,
        };
    }

    /// <summary>
    /// WinGet shows range constraints (for example "&lt; 3.15.2" for the Python launcher) when
    /// the installed version is below a minimum. Strip the operator so the UI shows a version.
    /// </summary>
    internal static string NormalizeVersion(string value)
    {
        var trimmed = value.Trim();
        foreach (var prefix in (string[])["<=", ">=", "<", ">", "="])
        {
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                return trimmed[prefix.Length..].Trim();
            }
        }
        return trimmed;
    }
}
