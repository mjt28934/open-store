using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.Core.Sources;

/// <summary>
/// WinGet integration. Uses the winget CLI with <c>--disable-interactivity</c> and strict
/// argument lists; package metadata (installer URLs, hashes, switches, architecture) is read
/// from the community manifests served through jsDelivr, which avoids burning GitHub API quota.
/// </summary>
public sealed class WinGetSource : IPackageSource, IElevatedUninstaller
{
    public const string Executable = "winget.exe";

    private readonly ProcessRunner _runner;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<WinGetSource> _logger;

    public WinGetSource(ProcessRunner runner, IHttpClientFactory httpFactory, ILogger<WinGetSource> logger)
    {
        _runner = runner;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public PackageSourceKind Kind => PackageSourceKind.WinGet;
    public string DisplayName => "WinGet";

    private static readonly TimeSpan SearchTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan QuickTimeout = TimeSpan.FromSeconds(45);

    public async Task<SourceInfo> GetStatusAsync(CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(Executable, ["--version"], QuickTimeout, "winget-version", ct).ConfigureAwait(false);
        var version = TerminalText.Lines(result.StandardOutput).FirstOrDefault()?.Trim();
        var available = result.Success && !string.IsNullOrEmpty(version);

        var sources = await _runner.RunAsync(Executable, ["source", "list"], QuickTimeout, "winget-sources", ct).ConfigureAwait(false);
        var sourceRows = TerminalText.ParseTable(sources.StandardOutput);

        return new SourceInfo
        {
            Kind = Kind,
            Name = DisplayName,
            Description = "Windows Package Manager. Microsoft's official CLI and the largest catalog of Windows software.",
            IsEnabled = true,
            IsAvailable = available,
            Version = version?.Replace("v", string.Empty),
            StatusText = available ? "Connected" : "Not installed",
            DetailText = available ? $"{sourceRows.Count} repository configured" : "Install App Installer from the Microsoft Store",
            CanConfigure = false,
            RepositoryCount = sourceRows.Count,
            Glyph = "\uE74C",
            IsBuiltIn = true,
        };
    }

    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        // `winget search` without a query dumps the catalog in id order, which starts with
        // obscure packages and has no ranking at all. For stored browsing the curated set of
        // well known products is far more useful, and every card is resolved by `winget show`.
        if (string.IsNullOrWhiteSpace(query.Text))
        {
            if (query.Offset > 0) return SearchResult.Empty;
            var featured = await GetFeaturedAsync(ct).ConfigureAwait(false);
            var items = featured.Where(p => query.Category is null ||
                string.Equals(p.Category, query.Category, StringComparison.OrdinalIgnoreCase)).ToList();
            return new SearchResult(Sort(items, query).ToList(), items.Count, false);
        }

        var arguments = new List<string> { "search" };
        if (!string.IsNullOrWhiteSpace(query.Text)) arguments.Add("--query");
        if (!string.IsNullOrWhiteSpace(query.Text)) arguments.Add(query.Text);
        arguments.AddRange(["--source", "winget", "--accept-source-agreements", "--disable-interactivity"]);
        arguments.AddRange(["--count", Math.Clamp(Math.Max(query.Limit + query.Offset, 30), 1, 1000).ToString()]);

        var result = await _runner.RunAsync(Executable, arguments, SearchTimeout, "winget-search", ct).ConfigureAwait(false);

        // WinGet occasionally returns exit code 0 with completely empty output (its source
        // index is being refreshed in the background). Treat that as "no answer yet" and ask
        // once more instead of reporting an empty catalog to the UI.
        if (string.IsNullOrWhiteSpace(result.StandardOutput) && !result.TimedOut && !ct.IsCancellationRequested)
        {
            _logger.LogDebug("winget search returned no output; retrying once");
            await Task.Delay(TimeSpan.FromMilliseconds(700), ct).ConfigureAwait(false);
            result = await _runner.RunAsync(Executable, arguments, SearchTimeout, "winget-search-retry", ct).ConfigureAwait(false);
        }

        if (!result.Success && result.ExitCode != 0)
        {
            _logger.LogWarning("winget search failed: {Error}", TerminalText.Clean(result.StandardError).Trim());
            return SearchResult.Empty;
        }

        if (string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            _logger.LogWarning("winget search returned no rows for {Query}", query.Text);
        }

        var rows = TerminalText.ParseTable(result.StandardOutput);
        var packages = new List<Package>();
        foreach (var row in rows)
        {
            if (row.Length < 3) continue;
            var id = row[1];
            if (string.IsNullOrWhiteSpace(id) || !id.Contains('.')) continue;
            packages.Add(new Package
            {
                Id = PackageMetadata.NormalizeId("winget", id),
                Source = PackageSourceKind.WinGet,
                PackageId = id,
                Name = row[0],
                Version = row[2],
                Category = PackageMetadata.DetectCategory(row[0], null),
                InstallerFormat = InstallerFormat.Exe,
                IsOfficial = true,
            });
        }

        var ordered = Sort(packages, query).ToList();
        var page = ordered.Skip(query.Offset).Take(query.Limit).ToList();
        return new SearchResult(page, ordered.Count, ordered.Count > query.Offset + query.Limit);
    }

    private static IEnumerable<Package> Sort(IEnumerable<Package> packages, SearchQuery query) => query.SortBy switch
    {
        "name" => packages.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase),
        "updated" => packages.OrderByDescending(p => p.UpdatedAt ?? DateTimeOffset.MinValue),
        "rating" => packages.OrderByDescending(p => p.Popularity),
        _ => packages.OrderBy(p => p.Name.Length).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase),
    };

    public async Task<Package?> GetDetailsAsync(string packageId, CancellationToken ct = default) =>
        await GetDetailsCoreAsync(packageId, enrich: true, ct).ConfigureAwait(false);

    /// <summary>
    /// Details without the optional jsDelivr manifest fetch. The shelf only needs the name,
    /// publisher and description that <c>winget show</c> already returns, and waiting on two
    /// extra CDN requests per card was enough to time out whole shelves.
    /// </summary>
    internal Task<Package?> GetSummaryAsync(string packageId, CancellationToken ct = default) =>
        GetDetailsCoreAsync(packageId, enrich: false, ct);

    private async Task<Package?> GetDetailsCoreAsync(string packageId, bool enrich, CancellationToken ct)
    {
        var result = await _runner.RunAsync(Executable,
            ["show", "--id", packageId, "--exact", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"],
            QuickTimeout, "winget-show", ct).ConfigureAwait(false);

        // WinGet intermittently fails a `show` with a transport error while its index is busy.
        // One immediate retry recovers most of those instead of dropping the app from a shelf.
        if (!result.Success && !result.TimedOut && !ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
            result = await _runner.RunAsync(Executable,
                ["show", "--id", packageId, "--exact", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"],
                QuickTimeout, "winget-show-retry", ct).ConfigureAwait(false);
        }

        if (!result.Success) return null;

        var fields = ParseShowOutput(result.StandardOutput);
        var package = new Package
        {
            Id = PackageMetadata.NormalizeId("winget", packageId),
            Source = PackageSourceKind.WinGet,
            PackageId = packageId,
            IsOfficial = true,
            InstallerFormat = InstallerFormat.Exe,
        };

        package.Name = fields.GetValueOrDefault("Found") ?? ParseFoundName(result.StandardOutput) ?? packageId;
        package.Version = fields.GetValueOrDefault("Version") ?? string.Empty;
        package.Publisher = fields.GetValueOrDefault("Publisher") ?? string.Empty;
        package.Description = fields.GetValueOrDefault("Description") ?? string.Empty;
        package.ShortDescription = PackageMetadata.Summarize(package.Description);
        package.HomepageUrl = fields.GetValueOrDefault("Homepage") ?? fields.GetValueOrDefault("Publisher Url");
        package.License = fields.GetValueOrDefault("License");
        package.LicenseUrl = fields.GetValueOrDefault("License Url");
        package.ReleaseNotes = fields.GetValueOrDefault("Release Notes");
        package.ReleaseNotesUrl = fields.GetValueOrDefault("Release Notes Url");
        package.Category = PackageMetadata.DetectCategory(package.Name, package.Description);

        // "Found 7-Zip [7zip.7zip]" carries the display name; strip the id footer.
        if (package.Name.Contains('['))
        {
            package.Name = package.Name[..package.Name.LastIndexOf('[')].Trim();
        }

        var architecture = fields.GetValueOrDefault("Architecture") ?? fields.GetValueOrDefault("Installer Type");
        package.Architecture = PackageMetadata.ParseArchitecture(architecture);
        if (package.Architecture == PackageArchitecture.Unknown) package.Architecture = PackageMetadata.HostArchitecture;

        if (enrich) await TryEnrichFromManifestAsync(package, ct).ConfigureAwait(false);
        return package;
    }

    /// <summary>Pulls installer url, hash, switches and license from the public winget-pkgs manifest.</summary>
    private async Task TryEnrichFromManifestAsync(Package package, CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("github-cdn");
            var id = package.PackageId;
            var version = package.Version;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version)) return;

            // Enrichment is a nice-to-have; cap it so a slow CDN cannot stall the page that
            // asked for the package. The installer itself is resolved by winget, not from here.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            ct = budget.Token;

            var path = ManifestPath(id, version);
            var localeUrl = $"https://cdn.jsdelivr.net/gh/microsoft/winget-pkgs@master/manifests/{path}/{id}.locale.en-US.yaml";
            var installerUrl = $"https://cdn.jsdelivr.net/gh/microsoft/winget-pkgs@master/manifests/{path}/{id}.installer.yaml";

            var localeYaml = await client.GetStringAsync(localeUrl, ct).ConfigureAwait(false);
            var locale = MiniYaml.Parse(localeYaml);

            // Only overwrite when the manifest actually carries a value; an empty scalar
            // (or a failed parse) must not wipe what `winget show` already returned.
            if (MiniYaml.Str(locale, "Publisher") is { Length: > 0 } publisher) package.Publisher = publisher;
            // The CLI prints a fuller description than the one-line manifest summary, so the
            // manifest only fills the gap when the CLI had nothing.
            if (string.IsNullOrWhiteSpace(package.Description) &&
                MiniYaml.Str(locale, "ShortDescription") is { Length: > 0 } shortDescription)
            {
                package.Description = shortDescription;
            }
            package.ShortDescription = PackageMetadata.Summarize(package.Description);
            package.HomepageUrl = MiniYaml.Str(locale, "PackageUrl") ?? package.HomepageUrl;
            package.License = MiniYaml.Str(locale, "License") ?? package.License;
            package.LicenseUrl = MiniYaml.Str(locale, "LicenseUrl") ?? package.LicenseUrl;
            package.ReleaseNotes = MiniYaml.Str(locale, "ReleaseNotes") ?? package.ReleaseNotes;
            package.ReleaseNotesUrl = MiniYaml.Str(locale, "ReleaseNotesUrl") ?? package.ReleaseNotesUrl;
            package.RepositoryUrl = MiniYaml.Str(locale, "ProjectSourceUrl") ?? package.RepositoryUrl;
            package.DownloadUrl = MiniYaml.Str(locale, "InstallerUrl") ?? package.DownloadUrl;
            package.Tags = MiniYaml.Strings(locale, "Tags");
            package.Category = PackageMetadata.DetectCategory(package.Name, package.Description, package.Tags);
            package.IconUrl ??= MiniYaml.Str(locale, "IconUrl");

            if (await TryGetStringAsync(client, installerUrl, ct).ConfigureAwait(false) is { } installerYaml)
            {
                var installer = MiniYaml.Parse(installerYaml);
                var installers = MiniYaml.Items(installer, "Installers");
                var match = SelectInstaller(installers);
                if (match is not null)
                {
                    package.Architecture = PackageMetadata.ParseArchitecture(MiniYaml.Str(match, "Architecture"));
                    package.DownloadUrl = MiniYaml.Str(match, "InstallerUrl") ?? package.DownloadUrl;
                    package.Sha256 = MiniYaml.Str(match, "InstallerSha256");
                    package.InstallerFormat = MapInstallerType(MiniYaml.Str(match, "InstallerType"));
                    if (long.TryParse(MiniYaml.Str(match, "InstallerSize"), out var size)) package.DownloadSize = size;
                    var elevation = MiniYaml.Str(installer, "ElevationRequirement");
                    package.RequiresElevation = elevation is "elevatesSelf" or "elevationRequired";
                }
                package.ReleaseNotesUrl ??= MiniYaml.Str(installer, "ReleaseNotesUrl");
                package.DownloadUrl ??= MiniYaml.Str(installer, "InstallerUrl");
            }
        }
        catch (Exception ex)
        {
            // Metadata enrichment is optional; the CLI still has everything needed to install.
            _logger.LogDebug(ex, "Manifest enrichment failed for {Id}", package.PackageId);
        }
    }

    private static async Task<string?> TryGetStringAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : null;
        }
        catch { return null; }
    }

    private static MiniYaml.YamlNode? SelectInstaller(IReadOnlyList<MiniYaml.YamlNode> installers)
    {
        var hostArch = PackageMetadata.HostArchitecture.ToString().ToLowerInvariant();
        var preferred = installers.FirstOrDefault(i =>
            string.Equals(MiniYaml.Str(i, "Architecture"), hostArch, StringComparison.OrdinalIgnoreCase));
        preferred ??= installers.FirstOrDefault(i =>
            PackageMetadata.ParseArchitecture(MiniYaml.Str(i, "Architecture")) == PackageArchitecture.X64);
        return preferred ?? installers.FirstOrDefault();
    }

    public static string ManifestPath(string packageId, string version)
    {
        // WinGet lays manifests out by first letter, then publisher, then package id.
        // ids look like "Publisher.Package" and can have sub paths in rare cases.
        var segments = packageId.Split('.');
        var first = packageId[..1].ToLowerInvariant();
        var parts = new List<string> { first };
        parts.AddRange(segments[..^1]);
        parts.Add(segments[^1]);
        parts.Add(version);
        return string.Join('/', parts);
    }

    internal static InstallerFormat MapInstallerType(string? type) => type?.ToLowerInvariant() switch
    {
        "msi" or "wix" => InstallerFormat.Msi,
        "msix" => InstallerFormat.Msix,
        "appx" => InstallerFormat.Appx,
        "zip" => InstallerFormat.Zip,
        "inno" or "nullsoft" or "nsis" or "exe" or "burn" or "squirrel" or "portable" => InstallerFormat.Exe,
        _ => InstallerFormat.Exe,
    };

    /// <summary>
    /// winget prints "Found 7-Zip [7zip.7zip]" before the field list. That line has no colon,
    /// so the generic field parser cannot see it; read it explicitly.
    /// </summary>
    internal static string? ParseFoundName(string output)
    {
        foreach (var line in TerminalText.Clean(output).Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("Found ", StringComparison.OrdinalIgnoreCase)) continue;

            var text = trimmed[6..].Trim();
            var bracket = text.LastIndexOf('[');
            if (bracket > 0) text = text[..bracket].Trim();
            return text.Length == 0 ? null : text;
        }
        return null;
    }

    public static Dictionary<string, string> ParseShowOutput(string output)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? blockKey = null;
        var block = new List<string>();

        void Flush()
        {
            if (blockKey is null || block.Count == 0) return;
            // Tags are one per line; prose keeps its paragraphs but drops the terminal's
            // hard wrapping so the description reflows to the window width.
            string text;
            if (blockKey is "Tags")
            {
                text = string.Join('\n', block).Trim();
            }
            else
            {
                var paragraphs = new List<string>();
                var current = new List<string>();
                foreach (var l in block)
                {
                    if (l.Length == 0)
                    {
                        if (current.Count > 0) paragraphs.Add(string.Join(' ', current));
                        current.Clear();
                        continue;
                    }
                    current.Add(l);
                }
                if (current.Count > 0) paragraphs.Add(string.Join(' ', current));
                text = string.Join("\n\n", paragraphs);
            }
            if (text.Length > 0 && !fields.ContainsKey(blockKey)) fields[blockKey] = text;
            block.Clear();
            blockKey = null;
        }

        foreach (var raw in TerminalText.Clean(output).Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0)
            {
                // A blank line still separates paragraphs inside a prose block.
                if (blockKey is not null and not "Tags") block.Add(string.Empty);
                continue;
            }
            var indented = line[0] is ' ' or '\t';
            var trimmed = line.TrimStart();

            // `winget show` prints multi-line values as "Description:" followed by an
            // indented block. Without this the field is empty and every app looks like
            // it published no description.
            if (blockKey is not null && indented)
            {
                var innerColon = trimmed.IndexOf(':');
                var looksLikeField = innerColon > 0 && innerColon < trimmed.Length - 1;
                if (!looksLikeField)
                {
                    block.Add(trimmed);
                    continue;
                }
                Flush();
            }

            // Any other line starts a new field, so the previous block has to be closed
            // first or its text would be attributed to the next empty header (Tags:, ...).
            Flush();

            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (key.Length == 0) continue;

            if (value.Length > 0)
            {
                if (!fields.ContainsKey(key)) fields[key] = value;
                else if (looksLikeContinuation(key, value)) fields[key] += $"\n{value}";
                continue;
            }

            if (IsBlockField(key)) blockKey = key;
        }

        Flush();
        return fields;
    }

    private static bool IsBlockField(string key) =>
        key is "Description" or "Release Notes" or "Documentation" or "Installation Notes" or "Tags";

    private static bool looksLikeContinuation(string key, string value) =>
        key is "Description" or "Release Notes" or "Tags" or "Documentation" or "Installation Notes";

    public async Task<IReadOnlyList<string>> GetVersionsAsync(string packageId, CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(Executable,
            ["show", "--id", packageId, "--exact", "--versions", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"],
            QuickTimeout, "winget-versions", ct).ConfigureAwait(false);
        if (!result.Success) return [];
        return TerminalText.Lines(result.StandardOutput)
            .Where(l => l.Length > 0 && !l.StartsWith("Found", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("Version", StringComparison.OrdinalIgnoreCase))
            .Where(l => !l.StartsWith('-') && l.Any(char.IsDigit))
            .ToList();
    }

    public Task<InstallRequest> PrepareInstallAsync(InstallRequest request, CancellationToken ct = default) => Task.FromResult(request);

    public async Task<InstallResult> InstallAsync(InstallRequest request, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        var package = request.Package;
        progress.Report(new InstallProgress(5, "Preparing", $"Resolving {package.Name}"));

        var arguments = new List<string> { request.IsUpdate ? "upgrade" : "install", "--id", package.PackageId, "--exact", "--source", "winget" };
        arguments.Add("--accept-package-agreements");
        arguments.Add("--accept-source-agreements");
        arguments.Add("--disable-interactivity");
        if (request.Silent) arguments.Add("--silent");
        else arguments.Add("--interactive");
        if (!string.IsNullOrWhiteSpace(request.TargetVersion)) arguments.AddRange(["--version", request.TargetVersion!]);
        if (!string.IsNullOrWhiteSpace(request.InstallLocation)) arguments.AddRange(["--location", request.InstallLocation!]);
        if (request.ExtraArguments.Count > 0) arguments.AddRange(["--custom", string.Join(' ', request.ExtraArguments)]);

        progress.Report(new InstallProgress(15, request.IsUpdate ? "Updating" : "Installing", $"{DisplayName} is running"));
        var result = await _runner.RunAsync(Executable, arguments, InstallTimeout, $"winget-{(request.IsUpdate ? "upgrade" : "install")}-{package.PackageId}", ct).ConfigureAwait(false);

        if (result.TimedOut) return InstallResult.Fail("The installer timed out after 30 minutes.", result.LogPath);
        if (ct.IsCancellationRequested) return InstallResult.Cancelled();

        var output = TerminalText.Clean(result.StandardOutput + "\n" + result.StandardError);

        // winget returns 0x8A15003B when already up to date; that is a success for our purposes.
        if (result.ExitCode == unchecked((int)0x8A15003B))
        {
            progress.Report(new InstallProgress(100, "Already installed"));
            return InstallResult.Ok("Already up to date.", package.Version);
        }

        if (result.ExitCode != 0)
        {
            var friendly = TerminalText.DescribeExitCode(result.ExitCode, "WinGet");
            if (output.Contains("No applicable installer", StringComparison.OrdinalIgnoreCase))
                friendly = TerminalText.DescribeExitCode(unchecked((int)0x8A15002B), "WinGet");
            if (output.Contains("hash", StringComparison.OrdinalIgnoreCase) && output.Contains("mismatch", StringComparison.OrdinalIgnoreCase))
                friendly = TerminalText.DescribeExitCode(unchecked((int)0x8A150061), "WinGet");
            return InstallResult.Fail(friendly, result.LogPath);
        }

        if (output.Contains("restart", StringComparison.OrdinalIgnoreCase) && output.Contains("required", StringComparison.OrdinalIgnoreCase))
        {
            progress.Report(new InstallProgress(100, "Restart required"));
        }

        progress.Report(new InstallProgress(100, "Verifying"));
        var verified = await GetInstalledVersionAsync(package.PackageId, ct).ConfigureAwait(false);
        progress.Report(new InstallProgress(100, "Completed"));
        return InstallResult.Ok($"{(request.IsUpdate ? "Updated" : "Installed")} {package.Name}.", verified ?? request.TargetVersion ?? package.Version);
    }

    public async Task<InstallResult> UninstallAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        progress.Report(new InstallProgress(10, "Uninstalling", "Preparing removal"));
        var result = await _runner.RunAsync(Executable, UninstallArguments(packageId),
            InstallTimeout, $"winget-uninstall-{packageId}", ct).ConfigureAwait(false);

        if (result.TimedOut) return InstallResult.Fail("Uninstall timed out.", result.LogPath);
        if (ct.IsCancellationRequested) return InstallResult.Cancelled();

        var output = TerminalText.Clean(result.StandardOutput + "\n" + result.StandardError);
        if (result.ExitCode == unchecked((int)0x8A15010B) || output.Contains("No installed package", StringComparison.OrdinalIgnoreCase))
            return InstallResult.Fail("This package is not registered with WinGet, so it cannot be removed through the package manager.", result.LogPath);

        if (NeedsElevation(result.ExitCode, output))
            return InstallResult.FailElevation(TerminalText.DescribeExitCode(result.ExitCode, "WinGet"), result.LogPath);
        if (!result.Success)
            return InstallResult.Fail(TerminalText.DescribeExitCode(result.ExitCode, "WinGet"), result.LogPath);

        // Do not claim success on the exit code alone: confirm the package is really gone.
        progress.Report(new InstallProgress(90, "Verifying"));
        var stillInstalled = await GetInstalledVersionAsync(packageId, ct).ConfigureAwait(false);
        progress.Report(new InstallProgress(100, "Completed"));
        return stillInstalled is null
            ? InstallResult.Ok("Application removed.")
            : InstallResult.Fail("WinGet reported success but the package is still installed. It may still be removing; rescan in a moment.", result.LogPath);
    }

    /// <summary>Retries removal with a UAC prompt after the first attempt asked for elevation.</summary>
    public async Task<InstallResult> UninstallElevatedAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        progress.Report(new InstallProgress(30, "Waiting for administrator approval", "Approve the Windows prompt to remove this package."));
        var result = await _runner.RunElevatedAsync(Executable, UninstallArguments(packageId),
            TimeSpan.FromMinutes(15), $"winget-uninstall-elevated-{packageId}", ct).ConfigureAwait(false);

        if (result.TimedOut) return InstallResult.Fail("The elevated uninstall timed out.", result.LogPath);
        if (result.ExitCode is -2) return InstallResult.Cancelled();
        if (result.ExitCode is -3) return InstallResult.Fail("Administrator rights are required and the prompt could not be shown. Restart Open Store as administrator.", result.LogPath);
        if (result.ExitCode != 0)
            return InstallResult.Fail(TerminalText.DescribeExitCode(result.ExitCode, "WinGet"), result.LogPath);

        progress.Report(new InstallProgress(90, "Verifying"));
        var stillInstalled = await GetInstalledVersionAsync(packageId, ct).ConfigureAwait(false);
        progress.Report(new InstallProgress(100, "Completed"));
        return stillInstalled is null
            ? InstallResult.Ok("Application removed.")
            : InstallResult.Fail("WinGet reported success but the package is still installed. Rescan in a moment.", result.LogPath);
    }

    private static string[] UninstallArguments(string packageId) =>
        ["uninstall", "--id", packageId, "--exact", "--silent", "--accept-source-agreements", "--disable-interactivity"];

    private static bool NeedsElevation(int exitCode, string output) =>
        exitCode == unchecked((int)0x8A150109) ||
        // WinGet forwards the MSI result; 1603 from a machine-wide package means it was not elevated.
        output.Contains("Uninstall failed with exit code: 1603", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("Uninstall failed with exit code: 1925", StringComparison.OrdinalIgnoreCase) ||
        (output.Contains("elevation", StringComparison.OrdinalIgnoreCase) &&
         (output.Contains("requires", StringComparison.OrdinalIgnoreCase) || output.Contains("required", StringComparison.OrdinalIgnoreCase)));

    public async Task<string?> GetInstalledVersionAsync(string packageId, CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(Executable,
            ["list", "--id", packageId, "--exact", "--accept-source-agreements", "--disable-interactivity"],
            QuickTimeout, "winget-list-one", ct).ConfigureAwait(false);
        var rows = TerminalText.ParseTable(result.StandardOutput);
        var row = rows.FirstOrDefault(r => r.Length >= 3 && string.Equals(r[1], packageId, StringComparison.OrdinalIgnoreCase));
        return row is { Length: >= 3 } ? row[2] : null;
    }

    public async Task<IReadOnlyList<Package>> GetFeaturedAsync(CancellationToken ct = default)
    {
        // Featured items are a curated list of well known ids; details come from the live source.
        // The shelf only needs summary fields, so it skips the optional CDN manifest fetch.
        string[] featured = ["Microsoft.VisualStudioCode", "7zip.7zip", "VideoLAN.VLC", "Git.Git", "Mozilla.Firefox", "Microsoft.PowerToys", "Spotify.Spotify", "Discord.Discord"];

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));

        var tasks = featured.Select(async id =>
        {
            try
            {
                using var perItem = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                perItem.CancelAfter(TimeSpan.FromSeconds(26));
                return await GetSummaryAsync(id, perItem.Token).ConfigureAwait(false);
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
