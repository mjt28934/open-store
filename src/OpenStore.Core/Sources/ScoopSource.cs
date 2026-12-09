using System.Net;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.Core.Sources;

/// <summary>
/// Scoop integration. Reads bucket manifests directly from the public Scoop repositories
/// (so search works before Scoop is installed) and drives scoop.cmd for install/update/
/// uninstall. Manifest JSON is read with System.Text.Json; no scripts are executed.
/// </summary>
public sealed class ScoopSource : IPackageSource
{
    private const string ScoopExe = "scoop.cmd";

    /// <summary>Well known buckets. Custom buckets add to this list from Settings.</summary>
    private static readonly (string Name, string Repo, string Branch)[] BuiltInBuckets =
    [
        ("main", "ScoopInstaller/Main", "master"),
        ("extras", "ScoopInstaller/Extras", "master"),
        ("versions", "ScoopInstaller/Versions", "master"),
        ("nerd-fonts", "matthewjberger/scoop-nerd-fonts", "master"),
        ("games", "ScoopInstaller/Games", "master"),
    ];

    private readonly IHttpClientFactory _httpFactory;
    private readonly ProcessRunner _runner;
    private readonly SettingsService _settings;
    private readonly ILogger<ScoopSource> _logger;
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private Dictionary<string, List<ScoopManifest>>? _index;
    private DateTimeOffset _indexBuiltAt;

    public ScoopSource(IHttpClientFactory httpFactory, ProcessRunner runner, SettingsService settings, ILogger<ScoopSource> logger)
    {
        _httpFactory = httpFactory;
        _runner = runner;
        _settings = settings;
        _logger = logger;
    }

    public PackageSourceKind Kind => PackageSourceKind.Scoop;
    public string DisplayName => "Scoop";

    public async Task<SourceInfo> GetStatusAsync(CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(ScoopExe, ["--version"], TimeSpan.FromSeconds(20), "scoop-version", ct).ConfigureAwait(false);
        var version = TerminalText.Lines(result.StandardOutput).FirstOrDefault();
        var installed = result.Success && !string.IsNullOrWhiteSpace(version);
        var buckets = installed ? await GetInstalledBucketsAsync(ct).ConfigureAwait(false) : new List<string>();

        return new SourceInfo
        {
            Kind = Kind,
            Name = DisplayName,
            Description = "Lightweight command line installer for portable tools. Manifests are plain Git repositories.",
            IsEnabled = true,
            IsAvailable = true,
            Version = installed ? version : null,
            StatusText = installed ? "Client installed" : "Catalog reachable",
            DetailText = installed
                ? $"{buckets.Count} bucket(s) installed on this machine."
                : "Browse manifests from GitHub. Install Scoop to enable installs.",
            CanConfigure = true,
            RepositoryCount = installed ? buckets.Count : BuiltInBuckets.Length,
            Glyph = "\uE7C3",
            IsBuiltIn = true,
        };
    }

    private async Task<List<string>> GetInstalledBucketsAsync(CancellationToken ct)
    {
        try
        {
            var result = await _runner.RunAsync(ScoopExe, ["bucket", "list"], TimeSpan.FromSeconds(30), "scoop-buckets", ct).ConfigureAwait(false);
            return TerminalText.Lines(result.StandardOutput)
                .Where(l => l.Length > 0 && !l.StartsWith("Name", StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty)
                .Where(l => l.Length > 0)
                .ToList();
        }
        catch { return []; }
    }

    private IEnumerable<(string Name, string Repo, string Branch)> AllBuckets()
    {
        foreach (var bucket in BuiltInBuckets) yield return bucket;
        foreach (var custom in _settings.Current.CustomScoopBuckets)
        {
            var parts = custom.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                yield return (parts[1], custom, "master");
            }
        }
    }

    private async Task<Dictionary<string, List<ScoopManifest>>> EnsureIndexAsync(CancellationToken ct)
    {
        await _indexGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_index is { Count: > 0 } && DateTimeOffset.UtcNow - _indexBuiltAt < TimeSpan.FromMinutes(30)) return _index;

            var index = await BuildIndexAsync(ct).ConfigureAwait(false);

            // A network hiccup must not be cached as "Scoop has no packages" for half an hour.
            // Retry once, and only keep the result when something was actually read.
            if (index.Count == 0 && !ct.IsCancellationRequested)
            {
                _logger.LogInformation("Scoop index came back empty; retrying once");
                await Task.Delay(TimeSpan.FromMilliseconds(600), ct).ConfigureAwait(false);
                index = await BuildIndexAsync(ct).ConfigureAwait(false);
            }

            if (index.Count == 0)
            {
                _logger.LogWarning("Scoop index is empty after a retry; buckets may be unreachable");
                return _index ?? index;
            }

            _index = index;
            _indexBuiltAt = DateTimeOffset.UtcNow;
            _logger.LogInformation("Scoop index built: {Count} packages", index.Count);
            return index;
        }
        finally
        {
            _indexGate.Release();
        }
    }

    private async Task<Dictionary<string, List<ScoopManifest>>> BuildIndexAsync(CancellationToken ct)
    {
        var index = new Dictionary<string, List<ScoopManifest>>(StringComparer.OrdinalIgnoreCase);
        var client = _httpFactory.CreateClient("github-cdn");
        var tasks = AllBuckets().Select(bucket => LoadBucketAsync(client, bucket, ct)).ToList();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        foreach (var manifests in results)
        {
            foreach (var manifest in manifests)
            {
                if (!index.TryGetValue(manifest.Name, out var list))
                {
                    list = new List<ScoopManifest>();
                    index[manifest.Name] = list;
                }
                list.Add(manifest);
            }
        }
        return index;
    }

    private async Task<IReadOnlyList<ScoopManifest>> LoadBucketAsync(HttpClient client, (string Name, string Repo, string Branch) bucket, CancellationToken ct)
    {
        try
        {
            var url = $"https://data.jsdelivr.com/v1/packages/gh/{bucket.Repo}@{bucket.Branch}?structure=flat";
            var json = await client.GetStringAsync(url, ct).ConfigureAwait(false);
            using var document = System.Text.Json.JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("files", out var files)) return [];

            var manifests = new List<ScoopManifest>();
            foreach (var file in files.EnumerateArray())
            {
                var name = file.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                if (!name.StartsWith("/bucket/", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.EndsWith(".min.json", StringComparison.OrdinalIgnoreCase)) continue;

                var packageName = Path.GetFileNameWithoutExtension(name);
                manifests.Add(new ScoopManifest { Name = packageName, Bucket = bucket.Name, Repo = bucket.Repo });
            }
            return manifests;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load Scoop bucket {Bucket}", bucket.Name);
            return [];
        }
    }

    private async Task<ScoopManifest?> FetchManifestAsync(string packageName, string? preferredBucket, CancellationToken ct)
    {
        var index = await EnsureIndexAsync(ct).ConfigureAwait(false);
        if (!index.TryGetValue(packageName, out var candidates) || candidates.Count == 0)
        {
            // Not in the cache; still try the main bucket directly (new packages appear often).
            candidates = [new ScoopManifest { Name = packageName, Bucket = "main", Repo = "ScoopInstaller/Main" }];
        }

        var ordered = preferredBucket is null
            ? candidates
            : candidates.OrderByDescending(c => string.Equals(c.Bucket, preferredBucket, StringComparison.OrdinalIgnoreCase)).ToList();

        var client = _httpFactory.CreateClient("github-cdn");
        foreach (var candidate in ordered.Take(3))
        {
            try
            {
                var url = $"https://cdn.jsdelivr.net/gh/{candidate.Repo}@master/bucket/{packageName}.json";
                var json = await client.GetStringAsync(url, ct).ConfigureAwait(false);
                using var document = System.Text.Json.JsonDocument.Parse(json);
                var manifest = MapManifest(document.RootElement, candidate.Name, candidate.Bucket);
                if (manifest is not null) return manifest;
            }
            catch { /* try the next bucket */ }
        }
        return null;
    }

    private static ScoopManifest? MapManifest(System.Text.Json.JsonElement root, string name, string bucket)
    {
        string? Str(string property) => root.TryGetProperty(property, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;

        var version = Str("version") ?? string.Empty;
        var description = Str("description") ?? string.Empty;
        var homepage = Str("homepage");
        var license = Str("license");

        var architecture = PackageArchitecture.Unknown;
        string? downloadUrl = null;
        string? hash = null;
        var format = InstallerFormat.Portable;

        if (root.TryGetProperty("architecture", out var archNode) && archNode.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            var preference = PackageMetadata.HostArchitecture == PackageArchitecture.Arm64 ? "arm64" : "64bit";
            var chosen = archNode.TryGetProperty(preference, out var node) ? node
                : archNode.TryGetProperty("64bit", out var x64) ? x64
                : archNode.TryGetProperty("32bit", out var x86) ? x86
                : default;

            if (chosen.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                var isArm = archNode.TryGetProperty("arm64", out var armNode) && chosen.Equals(armNode);
                var is64 = archNode.TryGetProperty("64bit", out var x64Node) && chosen.Equals(x64Node);
                architecture = isArm ? PackageArchitecture.Arm64 : is64 ? PackageArchitecture.X64 : PackageArchitecture.X86;
                downloadUrl = chosen.TryGetProperty("url", out var u) ? u.GetString() : null;
                hash = chosen.TryGetProperty("hash", out var h) ? h.GetString() : null;
            }
        }

        if (string.IsNullOrWhiteSpace(downloadUrl) && root.TryGetProperty("url", out var topUrl))
        {
            downloadUrl = topUrl.GetString();
            if (root.TryGetProperty("hash", out var topHash)) hash = topHash.GetString();
        }

        if (architecture == PackageArchitecture.Unknown)
        {
            architecture = downloadUrl is null ? PackageArchitecture.Neutral : PackageMetadata.HostArchitecture;
        }

        format = PackageMetadata.DetectFormat(downloadUrl);
        if (format == InstallerFormat.Unknown) format = InstallerFormat.Portable;

        return new ScoopManifest
        {
            Name = name,
            Bucket = bucket,
            Version = version,
            Description = description,
            Homepage = homepage,
            License = license,
            DownloadUrl = downloadUrl,
            Hash = NormalizeHash(hash),
            Architecture = architecture,
            Format = format,
        };
    }

    private static string? NormalizeHash(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash)) return null;
        var value = hash.Split(':') switch
        {
            var parts when parts.Length == 2 => parts[1],
            _ => hash,
        };
        return value.Length == 64 ? value.ToUpperInvariant() : null;
    }

    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var index = await EnsureIndexAsync(ct).ConfigureAwait(false);
        var text = query.Text?.Trim() ?? string.Empty;

        IEnumerable<ScoopManifest> matches = index.Values.SelectMany(v => v).DistinctBy(m => $"{m.Bucket}/{m.Name}");
        if (text.Length > 0)
        {
            matches = matches.Where(m =>
                m.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                m.Bucket.Contains(text, StringComparison.OrdinalIgnoreCase));
        }

        var unique = matches
            .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(m => m.Bucket == "main" ? 0 : 1).First())
            .ToList();

        var total = unique.Count;
        var page = unique
            .OrderBy(m => m.Name.Length)
            .ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)
            .Skip(query.Offset)
            .Take(Math.Clamp(query.Limit, 1, 200))
            .ToList();

        var packages = new List<Package>();
        foreach (var manifest in page)
        {
            // Only fully load the slice the user is about to see.
            var detailed = await FetchManifestAsync(manifest.Name, manifest.Bucket, ct).ConfigureAwait(false) ?? manifest;
            packages.Add(ToPackage(detailed));
        }

        if (!string.IsNullOrWhiteSpace(query.Category))
        {
            packages = packages.Where(p => string.Equals(p.Category, query.Category, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return new SearchResult(packages, total, query.Offset + packages.Count < total);
    }

    private static Package ToPackage(ScoopManifest manifest)
    {
        return new Package
        {
            Id = PackageMetadata.NormalizeId("scoop", manifest.Name),
            Source = PackageSourceKind.Scoop,
            PackageId = manifest.Name,
            Name = manifest.Name,
            Description = manifest.Description,
            ShortDescription = PackageMetadata.Summarize(manifest.Description),
            Version = manifest.Version,
            Publisher = "Scoop bucket: " + manifest.Bucket,
            HomepageUrl = manifest.Homepage,
            License = manifest.License,
            DownloadUrl = manifest.DownloadUrl,
            Sha256 = manifest.Hash,
            Architecture = manifest.Architecture,
            InstallerFormat = manifest.Format,
            Category = PackageMetadata.DetectCategory(manifest.Name, manifest.Description),
            IsOfficial = manifest.Bucket is "main",
            DownloadSize = null,
        };
    }

    public async Task<Package?> GetDetailsAsync(string packageId, CancellationToken ct = default)
    {
        var manifest = await FetchManifestAsync(packageId, null, ct).ConfigureAwait(false);
        return manifest is null ? null : ToPackage(manifest);
    }

    public async Task<IReadOnlyList<string>> GetVersionsAsync(string packageId, CancellationToken ct = default)
    {
        var details = await GetDetailsAsync(packageId, ct).ConfigureAwait(false);
        return details?.Version is { Length: > 0 } version ? [version] : [];
    }

    public Task<InstallRequest> PrepareInstallAsync(InstallRequest request, CancellationToken ct = default) => Task.FromResult(request);

    public async Task<InstallResult> InstallAsync(InstallRequest request, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        if (!await IsScoopInstalledAsync(ct).ConfigureAwait(false))
        {
            return InstallResult.Fail("Scoop is not installed. Its manifests are browsable here, but installing needs Scoop on this PC. See scoop.sh for the one-line installer.");
        }

        progress.Report(new InstallProgress(10, "Preparing", $"scoop {(request.IsUpdate ? "update" : "install")} {request.Package.PackageId}"));
        var arguments = new List<string> { request.IsUpdate ? "update" : "install", request.Package.PackageId };
        if (request.ExtraArguments.Count > 0) arguments.AddRange(request.ExtraArguments);

        progress.Report(new InstallProgress(30, request.IsUpdate ? "Updating" : "Installing", "Scoop is running"));
        var result = await _runner.RunAsync(ScoopExe, arguments, TimeSpan.FromMinutes(20), $"scoop-{request.Package.PackageId}", ct).ConfigureAwait(false);

        if (result.TimedOut) return InstallResult.Fail("Scoop timed out.", result.LogPath);
        if (ct.IsCancellationRequested) return InstallResult.Cancelled();

        var output = TerminalText.Clean(result.StandardOutput + result.StandardError);
        if (result.ExitCode != 0 || output.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
        {
            var line = output.Split('\n').FirstOrDefault(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase))?.Trim();
            return InstallResult.Fail(line ?? $"Scoop failed with exit code {result.ExitCode}.", result.LogPath);
        }

        progress.Report(new InstallProgress(100, "Completed"));
        return InstallResult.Ok($"{(request.IsUpdate ? "Updated" : "Installed")} {request.Package.Name}.", request.Package.Version);
    }

    public async Task<InstallResult> UninstallAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        if (!await IsScoopInstalledAsync(ct).ConfigureAwait(false))
        {
            return InstallResult.Fail("Scoop is not installed on this PC.");
        }

        progress.Report(new InstallProgress(25, "Uninstalling"));
        var result = await _runner.RunAsync(ScoopExe, ["uninstall", packageId], TimeSpan.FromMinutes(10), $"scoop-uninstall-{packageId}", ct).ConfigureAwait(false);
        if (result.TimedOut) return InstallResult.Fail("Scoop uninstall timed out.", result.LogPath);
        if (ct.IsCancellationRequested) return InstallResult.Cancelled();
        progress.Report(new InstallProgress(100, "Completed"));
        return result.Success ? InstallResult.Ok("Application removed.") : InstallResult.Fail($"Scoop failed with exit code {result.ExitCode}.", result.LogPath);
    }

    private async Task<bool> IsScoopInstalledAsync(CancellationToken ct)
    {
        try
        {
            var result = await _runner.RunAsync(ScoopExe, ["--version"], TimeSpan.FromSeconds(15), "scoop-version", ct).ConfigureAwait(false);
            return result.Success;
        }
        catch { return false; }
    }

    public async Task<IReadOnlyList<Package>> GetFeaturedAsync(CancellationToken ct = default)
    {
        string[] featured = ["neovim", "ripgrep", "fzf", "starship", "yazi", "mpv", "everything", "pngquant"];

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));

        var tasks = featured.Select(async name =>
        {
            try
            {
                using var perItem = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                perItem.CancelAfter(TimeSpan.FromSeconds(12));
                return await GetDetailsAsync(name, perItem.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Featured lookup failed for {Name}", name);
                return null;
            }
        }).ToList();

        var resolved = await Task.WhenAll(tasks).ConfigureAwait(false);
        return resolved.Where(p => p is not null).Select(p => p!).ToList();
    }

    private sealed class ScoopManifest
    {
        public string Name { get; init; } = string.Empty;
        public string Bucket { get; init; } = string.Empty;
        public string Repo { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string? Homepage { get; init; }
        public string? License { get; init; }
        public string? DownloadUrl { get; init; }
        public string? Hash { get; init; }
        public PackageArchitecture Architecture { get; init; }
        public InstallerFormat Format { get; init; }
    }
}
