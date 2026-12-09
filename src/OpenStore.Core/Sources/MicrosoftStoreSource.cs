using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.Core.Sources;

/// <summary>
/// Microsoft Store integration. Store apps are catalogued and installed through Winget's
/// msstore source, which is how Microsoft exposes Store packages to automation. A separate
/// source keeps Store traffic, ids and icons distinct from the winget community catalog.
/// </summary>
public sealed class MicrosoftStoreSource : IPackageSource, IElevatedUninstaller
{
    private const string Executable = "winget.exe";
    private const string StoreSource = "msstore";

    private readonly ProcessRunner _runner;
    private readonly ILogger<MicrosoftStoreSource> _logger;

    public MicrosoftStoreSource(ProcessRunner runner, ILogger<MicrosoftStoreSource> logger)
    {
        _runner = runner;
        _logger = logger;
    }

    public PackageSourceKind Kind => PackageSourceKind.MicrosoftStore;
    public string DisplayName => "Microsoft Store";

    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan QuickTimeout = TimeSpan.FromSeconds(45);

    /// <summary>A stable Store product used only to test that the msstore source answers.</summary>
    private const string ProbeProductId = "9NBLGGH4VVNH";

    public async Task<SourceInfo> GetStatusAsync(CancellationToken ct = default)
    {
        // `winget source list` is unreliable on some installs (it can exit 1 with no output even
        // though the source works). Probe it, and treat a successful msstore query as proof that
        // the source is registered.
        var result = await _runner.RunAsync(Executable, ["source", "list"], QuickTimeout, "store-sources", ct).ConfigureAwait(false);

        var available = result.Success && result.StandardOutput.Contains(StoreSource, StringComparison.OrdinalIgnoreCase);
        if (!available)
        {
            var probe = await _runner.RunAsync(Executable, ["show", "--id", ProbeProductId, "--exact", "--source", StoreSource, "--accept-source-agreements", "--disable-interactivity"], QuickTimeout, "store-probe", ct).ConfigureAwait(false);
            // "No package found" still proves the source answered; only a transport error means down.
            available = probe.Success || (probe.StandardError.Length > 0 && !probe.StandardError.Contains("12002", StringComparison.Ordinal));
        }

        return new SourceInfo
        {
            Kind = Kind,
            Name = DisplayName,
            Description = "UWP and packaged apps from Microsoft's Store, installed through the Store service.",
            IsEnabled = true,
            IsAvailable = available,
            Version = null,
            StatusText = available ? "Connected" : "Unavailable",
            DetailText = available
                ? "Store source is registered with Windows Package Manager."
                : "The msstore source is missing. Repair App Installer from the Store.",
            CanConfigure = false,
            RepositoryCount = available ? 1 : 0,
            Glyph = "\uE719",
            IsBuiltIn = true,
        };
    }

    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        // The Store source cannot enumerate its catalog: `winget search --source msstore` with no
        // query is rejected by the service, and retrying just burns a two minute timeout. Until
        // the user types something there is nothing to show, so answer immediately.
        if (string.IsNullOrWhiteSpace(query.Text)) return SearchResult.Empty;

        var arguments = new List<string> { "search", "--query", query.Text };
        arguments.AddRange(["--source", StoreSource, "--accept-source-agreements", "--disable-interactivity"]);
        arguments.AddRange(["--count", Math.Clamp(Math.Max(query.Limit + query.Offset, 30), 1, 1000).ToString()]);

        var result = await _runner.RunAsync(Executable, arguments, SearchTimeout, "store-search", ct).ConfigureAwait(false);
        if (!result.Success)
        {
            _logger.LogWarning("Store search failed: {Error}", TerminalText.Clean(result.StandardError).Trim());
            return SearchResult.Empty;
        }

        var rows = TerminalText.ParseTable(result.StandardOutput);
        var packages = new List<Package>();
        foreach (var row in rows)
        {
            if (row.Length < 2) continue;
            var id = row[1];
            // Store product ids are alphanumeric and 12 characters long.
            if (string.IsNullOrWhiteSpace(id) || id.Length != 12 || id.Contains('.')) continue;

            packages.Add(new Package
            {
                Id = PackageMetadata.NormalizeId("store", id),
                Source = PackageSourceKind.MicrosoftStore,
                PackageId = id,
                Name = row[0],
                Version = row.Length > 2 ? row[2] : string.Empty,
                InstallerFormat = InstallerFormat.Msix,
                Category = PackageMetadata.DetectCategory(row[0], null),
                Architecture = PackageMetadata.HostArchitecture,
                IsOfficial = true,
            });
        }

        packages = query.SortBy switch
        {
            "name" => packages.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            _ => packages.OrderBy(p => p.Name.Length).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
        };

        return new SearchResult(packages.Skip(query.Offset).Take(query.Limit).ToList(), packages.Count, packages.Count > query.Offset + query.Limit);
    }

    public async Task<Package?> GetDetailsAsync(string packageId, CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(Executable,
            ["show", "--id", packageId, "--exact", "--source", StoreSource, "--accept-source-agreements", "--disable-interactivity"],
            QuickTimeout, "store-show", ct).ConfigureAwait(false);
        if (!result.Success) return null;

        var fields = WinGetSource.ParseShowOutput(result.StandardOutput);
        var name = WinGetSource.ParseFoundName(result.StandardOutput)
                   ?? fields.GetValueOrDefault("Found")
                   ?? packageId;
        if (name.Contains('[')) name = name[..name.LastIndexOf('[')].Trim();

        var description = fields.GetValueOrDefault("Description") ?? string.Empty;
        return new Package
        {
            Id = PackageMetadata.NormalizeId("store", packageId),
            Source = PackageSourceKind.MicrosoftStore,
            PackageId = packageId,
            Name = name,
            Version = fields.GetValueOrDefault("Version") ?? string.Empty,
            Publisher = fields.GetValueOrDefault("Publisher") ?? string.Empty,
            Description = description,
            ShortDescription = PackageMetadata.Summarize(description),
            HomepageUrl = fields.GetValueOrDefault("Publisher Url"),
            License = fields.GetValueOrDefault("License"),
            ReleaseNotes = fields.GetValueOrDefault("Release Notes"),
            Category = PackageMetadata.DetectCategory(name, description),
            InstallerFormat = InstallerFormat.Msix,
            Architecture = PackageMetadata.HostArchitecture,
            IsOfficial = true,
            RequiresElevation = false,
        };
    }

    public async Task<IReadOnlyList<string>> GetVersionsAsync(string packageId, CancellationToken ct = default)
    {
        // The Store exposes a single current version to Winget; there is no version history feed.
        var details = await GetDetailsAsync(packageId, ct).ConfigureAwait(false);
        return details?.Version is { Length: > 0 } version ? [version] : [];
    }

    public Task<InstallRequest> PrepareInstallAsync(InstallRequest request, CancellationToken ct = default) => Task.FromResult(request);

    public async Task<InstallResult> InstallAsync(InstallRequest request, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        progress.Report(new InstallProgress(10, "Contacting Store", $"Resolving {request.Package.Name}"));

        var arguments = new List<string>
        {
            request.IsUpdate ? "upgrade" : "install",
            "--id", request.Package.PackageId,
            "--exact",
            "--source", StoreSource,
            "--accept-package-agreements",
            "--accept-source-agreements",
            "--disable-interactivity",
        };

        progress.Report(new InstallProgress(25, "Installing", "The Store install service is running"));
        var result = await _runner.RunAsync(Executable, arguments, TimeSpan.FromMinutes(30), $"store-install-{request.Package.PackageId}", ct).ConfigureAwait(false);

        if (result.TimedOut) return InstallResult.Fail("The Store install timed out.", result.LogPath);
        if (ct.IsCancellationRequested) return InstallResult.Cancelled();
        if (result.ExitCode == unchecked((int)0x8A15003B))
        {
            progress.Report(new InstallProgress(100, "Already installed"));
            return InstallResult.Ok("Already installed.");
        }
        if (result.ExitCode != 0)
        {
            return InstallResult.Fail(TerminalText.DescribeExitCode(result.ExitCode, "Microsoft Store"), result.LogPath);
        }

        progress.Report(new InstallProgress(100, "Completed"));
        return InstallResult.Ok($"{(request.IsUpdate ? "Updated" : "Installed")} {request.Package.Name}.");
    }

    public async Task<InstallResult> UninstallAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        progress.Report(new InstallProgress(25, "Uninstalling"));
        var result = await _runner.RunAsync(Executable, UninstallArguments(packageId),
            TimeSpan.FromMinutes(15), $"store-uninstall-{packageId}", ct).ConfigureAwait(false);
        if (result.TimedOut) return InstallResult.Fail("The Store uninstall timed out.", result.LogPath);
        if (ct.IsCancellationRequested) return InstallResult.Cancelled();

        var output = TerminalText.Clean(result.StandardOutput + "\n" + result.StandardError);
        if (NeedsElevation(result.ExitCode, output))
            return InstallResult.FailElevation(TerminalText.DescribeExitCode(result.ExitCode, "Microsoft Store"), result.LogPath);

        progress.Report(new InstallProgress(100, "Completed"));
        return result.Success ? InstallResult.Ok("Application removed.") : InstallResult.Fail(TerminalText.DescribeExitCode(result.ExitCode, "Microsoft Store"), result.LogPath);
    }

    /// <summary>Retries removal with a UAC prompt after the first attempt asked for elevation.</summary>
    public async Task<InstallResult> UninstallElevatedAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        progress.Report(new InstallProgress(40, "Waiting for administrator approval", "Approve the Windows prompt to remove this package."));
        var result = await _runner.RunElevatedAsync(Executable, UninstallArguments(packageId),
            TimeSpan.FromMinutes(15), $"store-uninstall-elevated-{packageId}", ct).ConfigureAwait(false);

        if (result.TimedOut) return InstallResult.Fail("The elevated Store uninstall timed out.", result.LogPath);
        if (result.ExitCode is -2) return InstallResult.Cancelled();
        if (result.ExitCode is -3)
            return InstallResult.Fail("Administrator rights are required and the prompt could not be shown. Restart Open Store as administrator.", result.LogPath);
        progress.Report(new InstallProgress(100, "Completed"));
        return result.ExitCode == 0
            ? InstallResult.Ok("Application removed.")
            : InstallResult.Fail(TerminalText.DescribeExitCode(result.ExitCode, "Microsoft Store"), result.LogPath);
    }

    private static string[] UninstallArguments(string packageId) =>
        ["uninstall", "--id", packageId, "--exact", "--source", StoreSource, "--accept-source-agreements", "--disable-interactivity"];

    private static bool NeedsElevation(int exitCode, string output) =>
        exitCode == unchecked((int)0x8A150109) ||
        output.Contains("Uninstall failed with exit code: 1603", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("Uninstall failed with exit code: 1925", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<Package>> GetFeaturedAsync(CancellationToken ct = default)
    {
        string[] featured = ["9NBLGGH4VVNH", "XP89DCGQ3K6VLD", "9NKSQGP7F2NH", "9WZDNCRFJBMP", "9NG1H8B3ZC7M", "9NBLGGH5R558"];

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));

        var tasks = featured.Select(async id =>
        {
            try
            {
                using var perItem = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                perItem.CancelAfter(TimeSpan.FromSeconds(12));
                return await GetDetailsAsync(id, perItem.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Featured lookup failed for {Id}", id);
                return null;
            }
        }).ToList();

        var resolved = await Task.WhenAll(tasks).ConfigureAwait(false);
        return resolved.Where(p => p is not null).Select(p => p!).ToList();
    }
}
