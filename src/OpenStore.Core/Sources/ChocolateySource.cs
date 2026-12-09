using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.Core.Sources;

/// <summary>
/// Chocolatey community repository integration. Search and metadata use the public OData
/// v2 feed (no choco.exe required, works even before Chocolatey is installed). Install,
/// update and uninstall go through choco.exe when it is present; otherwise the app reports
/// clearly that the Chocolatey client is required instead of pretending.
/// </summary>
public sealed class ChocolateySource : IPackageSource, IElevatedUninstaller
{
    private const string Feed = "https://community.chocolatey.org/api/v2";
    private const string ChocoExe = "choco.exe";

    private readonly IHttpClientFactory _httpFactory;
    private readonly ProcessRunner _runner;
    private readonly ILogger<ChocolateySource> _logger;

    public ChocolateySource(IHttpClientFactory httpFactory, ProcessRunner runner, ILogger<ChocolateySource> logger)
    {
        _httpFactory = httpFactory;
        _runner = runner;
        _logger = logger;
    }

    public PackageSourceKind Kind => PackageSourceKind.Chocolatey;
    public string DisplayName => "Chocolatey";

    public async Task<SourceInfo> GetStatusAsync(CancellationToken ct = default)
    {
        var version = await _runner.RunAsync(ChocoExe, ["--version"], TimeSpan.FromSeconds(30), "choco-version", ct).ConfigureAwait(false);
        var text = TerminalText.Lines(version.StandardOutput).FirstOrDefault();
        var installed = version.Success && !string.IsNullOrWhiteSpace(text);
        var reachable = await ProbeFeedAsync(ct).ConfigureAwait(false);

        return new SourceInfo
        {
            Kind = Kind,
            Name = DisplayName,
            Description = "Community package repository with 10,000+ Windows packages. Browsing works without the client.",
            IsEnabled = true,
            IsAvailable = reachable,
            Version = installed ? text : null,
            StatusText = installed ? "Client installed" : reachable ? "Catalog reachable" : "Offline",
            DetailText = installed
                ? "choco.exe detected. Install and update operations are available."
                : "The catalog is browsable. Install the Chocolatey client to enable installs.",
            CanConfigure = true,
            RepositoryCount = 1,
            Glyph = "\uE7B8",
            IsBuiltIn = true,
        };
    }

    private async Task<bool> ProbeFeedAsync(CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("api");
            using var response = await client.GetAsync($"{Feed}/\u0024metadata", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Chocolatey feed probe failed");
            return false;
        }
    }

    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var searchTerm = Uri.EscapeDataString($"'{query.Text.Replace("'", "''")}'");
        var filter = query.IncludePrerelease ? string.Empty : "&$filter=IsLatestVersion";
        var orderBy = query.SortBy is "popular" or "rating" ? "&$orderby=DownloadCount%20desc" : string.Empty;
        var url = $"{Feed}/Search()?$skip={query.Offset}&$top={Math.Clamp(query.Limit, 1, 100)}&searchTerm={searchTerm}&targetFramework=''&includePrerelease={query.IncludePrerelease.ToString().ToLowerInvariant()}{filter}{orderBy}";

        var entries = await FetchEntriesAsync(url, ct).ConfigureAwait(false);
        var packages = entries.Select(MapEntry).ToList();
        packages = ApplyFilters(packages, query).ToList();
        return new SearchResult(packages, packages.Count, packages.Count == query.Limit);
    }

    private static IEnumerable<Package> ApplyFilters(IEnumerable<Package> packages, SearchQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.Category))
        {
            packages = packages.Where(p => string.Equals(p.Category, query.Category, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            var text = query.Text.Trim();
            var exact = packages
                .Where(p => p.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || p.PackageId.Contains(text, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (exact.Count > 0) packages = exact;
        }
        return query.SortBy switch
        {
            "name" => packages.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase),
            "updated" => packages.OrderByDescending(p => p.PublishedAt),
            _ => packages.OrderByDescending(p => p.Popularity),
        };
    }

    public async Task<Package?> GetDetailsAsync(string packageId, CancellationToken ct = default)
    {
        var entries = await FetchEntriesAsync($"{Feed}/FindPackagesById()?id='{Uri.EscapeDataString(packageId)}'&$orderby=Version%20desc&$top=1", ct).ConfigureAwait(false);
        if (entries.Count == 0) return null;
        return MapEntry(entries[0]);
    }

    public async Task<IReadOnlyList<string>> GetVersionsAsync(string packageId, CancellationToken ct = default)
    {
        var url = $"{Feed}/FindPackagesById()?id='{Uri.EscapeDataString(packageId)}'&$orderby=Version%20desc";
        var entries = await FetchEntriesAsync(url, ct).ConfigureAwait(false);
        return entries.Select(e => e.Version).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().ToList();
    }

    public Task<InstallRequest> PrepareInstallAsync(InstallRequest request, CancellationToken ct = default) => Task.FromResult(request);

    public async Task<InstallResult> InstallAsync(InstallRequest request, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        if (await GetChocoVersionAsync(ct).ConfigureAwait(false) is null)
        {
            return InstallResult.Fail("The Chocolatey client is not installed. Browsing the catalog works without it, but installs need choco.exe. Install Chocolatey first (chocolatey.org/install), then retry.");
        }

        progress.Report(new InstallProgress(10, "Preparing", $"choco {(request.IsUpdate ? "upgrade" : "install")} {request.Package.PackageId}"));
        var arguments = new List<string>
        {
            request.IsUpdate ? "upgrade" : "install",
            request.Package.PackageId,
            "--yes",
            "--no-progress",
            "--limit-output",
            "--accept-license",
            "--disable-interactivity",
        };
        if (!request.Silent) arguments.Add("--not-silent");
        if (!string.IsNullOrWhiteSpace(request.TargetVersion)) arguments.AddRange(["--version", request.TargetVersion!]);

        progress.Report(new InstallProgress(25, request.IsUpdate ? "Updating" : "Installing", "Chocolatey is running"));
        var result = await _runner.RunAsync(ChocoExe, arguments, TimeSpan.FromMinutes(45), $"choco-{request.Package.PackageId}", ct).ConfigureAwait(false);

        if (result.TimedOut) return InstallResult.Fail("Chocolatey timed out after 45 minutes.", result.LogPath);
        if (ct.IsCancellationRequested) return InstallResult.Cancelled();

        var output = TerminalText.Clean(result.StandardOutput + result.StandardError);
        if (result.ExitCode != 0)
        {
            var message = output.Contains("not installed", StringComparison.OrdinalIgnoreCase) && output.Contains("elevat", StringComparison.OrdinalIgnoreCase)
                ? "Chocolatey needs administrator rights. Restart Open Store as administrator or enable elevation prompts in Settings."
                : $"Chocolatey failed with exit code {result.ExitCode}.";
            return InstallResult.Fail(message, result.LogPath);
        }

        progress.Report(new InstallProgress(100, "Completed"));
        return InstallResult.Ok($"{(request.IsUpdate ? "Updated" : "Installed")} {request.Package.Name}.", request.TargetVersion ?? request.Package.Version);
    }

    public async Task<InstallResult> UninstallAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        if (await GetChocoVersionAsync(ct).ConfigureAwait(false) is null)
        {
            return InstallResult.Fail("The Chocolatey client is not installed, so the package cannot be removed through Chocolatey.");
        }

        progress.Report(new InstallProgress(20, "Uninstalling"));
        var result = await _runner.RunAsync(ChocoExe, UninstallArguments(packageId),
            TimeSpan.FromMinutes(30), $"choco-uninstall-{packageId}", ct).ConfigureAwait(false);

        if (result.TimedOut) return InstallResult.Fail("Chocolatey uninstall timed out.", result.LogPath);
        if (ct.IsCancellationRequested) return InstallResult.Cancelled();

        var output = TerminalText.Clean(result.StandardOutput + "\n" + result.StandardError);
        if (!result.Success && NeedsElevation(output))
            return InstallResult.FailElevation("Chocolatey needs administrator rights to remove this package.", result.LogPath);
        if (!result.Success)
            return InstallResult.Fail($"Uninstall failed with exit code {result.ExitCode}.", result.LogPath);

        return await VerifyRemovedAsync(packageId, result.LogPath, ct).ConfigureAwait(false);
    }

    /// <summary>Retries removal with a UAC prompt after the first attempt asked for elevation.</summary>
    public async Task<InstallResult> UninstallElevatedAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        progress.Report(new InstallProgress(30, "Waiting for administrator approval", "Approve the Windows prompt to remove this package."));
        var result = await _runner.RunElevatedAsync(ChocoExe, UninstallArguments(packageId),
            TimeSpan.FromMinutes(30), $"choco-uninstall-elevated-{packageId}", ct).ConfigureAwait(false);

        if (result.TimedOut) return InstallResult.Fail("The elevated Chocolatey uninstall timed out.", result.LogPath);
        if (result.ExitCode is -2) return InstallResult.Cancelled();
        if (result.ExitCode is -3)
            return InstallResult.Fail("Administrator rights are required and the prompt could not be shown. Restart Open Store as administrator.", result.LogPath);
        if (result.ExitCode != 0)
            return InstallResult.Fail($"Chocolatey exited with code {result.ExitCode}.", result.LogPath);

        return await VerifyRemovedAsync(packageId, result.LogPath, ct).ConfigureAwait(false);
    }

    private static string[] UninstallArguments(string packageId) =>
        ["uninstall", packageId, "--yes", "--no-progress", "--limit-output", "--disable-interactivity"];

    private static bool NeedsElevation(string output) =>
        output.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("elevat", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("requires administrator", StringComparison.OrdinalIgnoreCase);

    private async Task<InstallResult> VerifyRemovedAsync(string packageId, string? logPath, CancellationToken ct)
    {
        var list = await _runner.RunAsync(ChocoExe,
            ["list", "--local-only", "--limit-output", packageId],
            TimeSpan.FromSeconds(60), "choco-list-one", ct).ConfigureAwait(false);

        if (!list.Success) return InstallResult.Ok("Application removed.");

        var stillInstalled = TerminalText.Lines(list.StandardOutput)
            .Any(l => l.StartsWith(packageId + "|", StringComparison.OrdinalIgnoreCase));
        return stillInstalled
            ? InstallResult.Fail("Chocolatey reported success but the package is still listed as installed.", logPath)
            : InstallResult.Ok("Application removed.");
    }

    private async Task<string?> GetChocoVersionAsync(CancellationToken ct)
    {
        try
        {
            var result = await _runner.RunAsync(ChocoExe, ["--version"], TimeSpan.FromSeconds(20), "choco-version", ct).ConfigureAwait(false);
            return result.Success ? TerminalText.Lines(result.StandardOutput).FirstOrDefault() : null;
        }
        catch { return null; }
    }

    public async Task<IReadOnlyList<Package>> GetFeaturedAsync(CancellationToken ct = default)
    {
        // The most downloaded packages in the feed, which is the closest thing to a store
        // ranking Chocolatey publishes. One request instead of eight detail lookups.
        var url = $"{Feed}/Search()?$filter=IsLatestVersion&$orderby=DownloadCount%20desc&$top=10&searchTerm=''&targetFramework=''&includePrerelease=false";
        var entries = await FetchEntriesAsync(url, ct).ConfigureAwait(false);
        return entries.Select(MapEntry).ToList();
    }

    /// <summary>Most downloaded packages in the feed, ordered by download count.</summary>
    public async Task<IReadOnlyList<Package>> GetPopularAsync(int limit, CancellationToken ct = default)
    {
        var top = Math.Clamp(limit, 1, 50);
        var url = $"{Feed}/Search()?$filter=IsLatestVersion&$orderby=DownloadCount%20desc&$top={top}&searchTerm=''&targetFramework=''&includePrerelease=false";
        var entries = await FetchEntriesAsync(url, ct).ConfigureAwait(false);
        return entries.Select(MapEntry).ToList();
    }

    private async Task<List<ChocoEntry>> FetchEntriesAsync(string url, CancellationToken ct)
    {
        // The community feed intermittently stalls for tens of seconds. Two bounded attempts
        // recover most of that without letting a dead feed hold the whole search open.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return await FetchEntriesOnceAsync(url, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt == 0)
            {
                _logger.LogDebug("Chocolatey feed timed out, retrying {Url}", url);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Chocolatey fetch failed for {Url}", url);
                return [];
            }
        }
        return [];
    }

    private async Task<List<ChocoEntry>> FetchEntriesOnceAsync(string url, CancellationToken ct)
    {
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attemptCts.CancelAfter(TimeSpan.FromSeconds(20));
        var token = attemptCts.Token;

        var client = _httpFactory.CreateClient("api");
        using var response = await client.GetAsync(url, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Chocolatey feed returned {Status} for {Url}", (int)response.StatusCode, url);
            return [];
        }

        var xml = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        var document = XDocument.Parse(xml);
        XNamespace atom = "http://www.w3.org/2005/Atom";
        XNamespace d = "http://schemas.microsoft.com/ado/2007/08/dataservices";
        XNamespace m = "http://schemas.microsoft.com/ado/2007/08/dataservices/metadata";

        var entries = new List<ChocoEntry>();
        foreach (var entry in document.Descendants(atom + "entry"))
        {
            var properties = entry.Element(m + "properties");
            if (properties is null) continue;

            string? Value(string name) => properties.Element(d + name)?.Value;

            entries.Add(new ChocoEntry
            {
                Id = Value("Id") ?? string.Empty,
                Version = Value("Version") ?? string.Empty,
                Title = Value("Title") ?? Value("Id") ?? string.Empty,
                Description = Value("Description") ?? string.Empty,
                Summary = Value("Summary"),
                Tags = Value("Tags"),
                ProjectUrl = Value("ProjectUrl"),
                IconUrl = Value("IconUrl"),
                LicenseUrl = Value("LicenseUrl"),
                ReleaseNotes = Value("ReleaseNotes"),
                DownloadCount = long.TryParse(Value("DownloadCount"), out var count) ? count : 0,
                Published = DateTimeOffset.TryParse(Value("Published"), out var published) ? published : null,
                PackageSize = long.TryParse(Value("PackageSize"), out var size) ? size : null,
                Authors = Value("Authors"),
                PackageHash = Value("PackageHash"),
                PackageHashAlgorithm = Value("PackageHashAlgorithm"),
            });
        }
        return entries;
    }

    private static Package MapEntry(ChocoEntry entry)
    {
        var tags = (entry.Tags ?? string.Empty).Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        return new Package
        {
            Id = PackageMetadata.NormalizeId("chocolatey", entry.Id),
            Source = PackageSourceKind.Chocolatey,
            PackageId = entry.Id,
            Name = string.IsNullOrWhiteSpace(entry.Title) ? entry.Id : entry.Title,
            Publisher = entry.Authors ?? string.Empty,
            Description = PackageMetadata.Summarize(entry.Description, 800),
            ShortDescription = PackageMetadata.Summarize(entry.Summary ?? entry.Description),
            Version = entry.Version,
            IconUrl = entry.IconUrl,
            HomepageUrl = entry.ProjectUrl,
            LicenseUrl = entry.LicenseUrl,
            ReleaseNotes = PackageMetadata.Summarize(entry.ReleaseNotes, 1200),
            PublishedAt = entry.Published,
            UpdatedAt = entry.Published,
            DownloadSize = entry.PackageSize,
            Sha256 = entry.PackageHashAlgorithm == "SHA256" ? entry.PackageHash : null,
            Tags = tags,
            Category = PackageMetadata.DetectCategory(entry.Title ?? entry.Id, entry.Description, tags),
            Popularity = Math.Min(100, Math.Log10(Math.Max(1, entry.DownloadCount)) * 14),
            InstallerFormat = InstallerFormat.Exe,
            IsOfficial = false,
        };
    }

    private sealed class ChocoEntry
    {
        public string Id { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public string? Title { get; init; }
        public string Description { get; init; } = string.Empty;
        public string? Summary { get; init; }
        public string? Tags { get; init; }
        public string? ProjectUrl { get; init; }
        public string? IconUrl { get; init; }
        public string? LicenseUrl { get; init; }
        public string? ReleaseNotes { get; init; }
        public long DownloadCount { get; init; }
        public DateTimeOffset? Published { get; init; }
        public long? PackageSize { get; init; }
        public string? Authors { get; init; }
        public string? PackageHash { get; init; }
        public string? PackageHashAlgorithm { get; init; }
    }
}
