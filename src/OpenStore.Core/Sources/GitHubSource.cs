using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Security;
using OpenStore.Core.Services;

namespace OpenStore.Core.Sources;

/// <summary>
/// GitHub integration. Uses the REST API (with an optional user token to raise rate limits)
/// for repository search and release metadata, then classifies release assets to find a
/// Windows installer that matches the host architecture. Downloads are verified against the
/// release digest when GitHub exposes one.
/// </summary>
public sealed class GitHubSource : IPackageSource
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly SettingsService _settings;
    private readonly SecureTokenStore _tokens;
    private readonly ILogger<GitHubSource> _logger;

    public GitHubSource(IHttpClientFactory httpFactory, SettingsService settings, SecureTokenStore tokens, ILogger<GitHubSource> logger)
    {
        _httpFactory = httpFactory;
        _settings = settings;
        _tokens = tokens;
        _logger = logger;
    }

    public PackageSourceKind Kind => PackageSourceKind.GitHub;
    public string DisplayName => "GitHub Releases";

    public async Task<SourceInfo> GetStatusAsync(CancellationToken ct = default)
    {
        try
        {
            var client = CreateClient();
            using var response = await client.GetAsync("https://api.github.com/rate_limit", ct).ConfigureAwait(false);
            var authenticated = _settings.Current.UseGitHubToken && _tokens.HasToken;
            return new SourceInfo
            {
                Kind = Kind,
                Name = DisplayName,
                Description = "Download installers and portable builds straight from open source release pages.",
                IsEnabled = true,
                IsAvailable = response.IsSuccessStatusCode,
                Version = authenticated ? "Authenticated" : "Anonymous",
                StatusText = response.IsSuccessStatusCode ? "Connected" : "Unavailable",
                DetailText = authenticated
                    ? "Using a personal access token. Higher rate limit."
                    : "Anonymous requests are limited to 60 calls per hour. Add a token in Settings.",
                CanConfigure = true,
                Glyph = "\uE8A5",
                IsBuiltIn = true,
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GitHub probe failed");
            return new SourceInfo
            {
                Kind = Kind,
                Name = DisplayName,
                Description = "Download installers and portable builds straight from open source release pages.",
                IsEnabled = true,
                IsAvailable = false,
                StatusText = "Offline",
                Glyph = "\uE8A5",
                CanConfigure = true,
            };
        }
    }

    private HttpClient CreateClient()
    {
        var client = _httpFactory.CreateClient("github");
        var token = _settings.Current.UseGitHubToken ? _tokens.GetToken() : null;
        if (!string.IsNullOrWhiteSpace(token))
        {
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
        if (!client.DefaultRequestHeaders.UserAgent.TryParseAdd("OpenStore/1.0"))
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenStore");
        }
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        // With no query, "windows installer" matched every README that mentions the phrase and
        // produced link lists sorted by stars. Browsing instead asks for repositories tagged as
        // Windows software and lets the classifier drop anything that is not a real app.
        var q = string.IsNullOrWhiteSpace(query.Text)
            ? "topic:windows"
            : $"{query.Text} in:name,description,readme";
        var perPage = Math.Clamp(query.Limit, 1, 50);
        var url = $"https://api.github.com/search/repositories?q={Uri.EscapeDataString(q)}&sort=stars&order=desc&per_page={perPage}";

        try
        {
            var client = CreateClient();
            using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("GitHub search {Status}", (int)response.StatusCode);
                return SearchResult.Empty;
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var document = System.Text.Json.JsonDocument.Parse(json);
            var items = document.RootElement.GetProperty("items");
            var results = new List<Package>();
            foreach (var item in items.EnumerateArray())
            {
                var package = MapRepository(item);
                if (package is not null) results.Add(package);
            }

            if (!string.IsNullOrWhiteSpace(query.Category))
            {
                results = results.Where(p => string.Equals(p.Category, query.Category, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            results = query.SortBy switch
            {
                "updated" => results.OrderByDescending(p => p.UpdatedAt).ToList(),
                "name" => results.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
                _ => results.OrderByDescending(p => p.Popularity).ToList(),
            };

            return new SearchResult(results, results.Count, results.Count == perPage);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GitHub search failed");
            return SearchResult.Empty;
        }
    }

    private Package? MapRepository(System.Text.Json.JsonElement item)
    {
        try
        {
            var fullName = item.GetProperty("full_name").GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(fullName)) return null;
            var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? fullName : fullName;
            var description = item.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty;
            var stars = item.TryGetProperty("stargazers_count", out var s) ? s.GetInt32() : 0;
            var pushed = item.TryGetProperty("pushed_at", out var p) && DateTimeOffset.TryParse(p.GetString(), out var pushedAt) ? pushedAt : (DateTimeOffset?)null;
            var homepage = item.TryGetProperty("homepage", out var h) ? h.GetString() : null;
            var owner = item.TryGetProperty("owner", out var o) && o.TryGetProperty("login", out var l) ? l.GetString() : null;
            var topics = item.TryGetProperty("topics", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Array
                ? t.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(x => x.Length > 0).ToList()
                : new List<string>();

            var (category, isLikelyWindows) = GitHubClassifier.Classify(name, description, topics);
            if (!isLikelyWindows) return null;

            return new Package
            {
                Id = PackageMetadata.NormalizeId("github", fullName),
                Source = PackageSourceKind.GitHub,
                PackageId = fullName,
                Name = name,
                Publisher = owner ?? "GitHub",
                Description = description,
                ShortDescription = PackageMetadata.Summarize(description),
                RepositoryUrl = $"https://github.com/{fullName}",
                HomepageUrl = string.IsNullOrWhiteSpace(homepage) ? $"https://github.com/{fullName}" : homepage,
                Category = category,
                Tags = topics,
                Popularity = Math.Min(100, Math.Log10(Math.Max(1, stars)) * 16),
                UpdatedAt = pushed,
                InstallerFormat = InstallerFormat.Exe,
                IsOfficial = true,
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not map repository");
            return null;
        }
    }

    public async Task<Package?> GetDetailsAsync(string packageId, CancellationToken ct = default)
    {
        try
        {
            var client = CreateClient();
            var repoJson = await client.GetStringAsync($"https://api.github.com/repos/{packageId}", ct).ConfigureAwait(false);
            using var repo = System.Text.Json.JsonDocument.Parse(repoJson);
            var root = repo.RootElement;

            var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? packageId : packageId;
            var owner = root.TryGetProperty("owner", out var o) && o.TryGetProperty("login", out var l) ? l.GetString() : null;
            var description = root.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty;
            var stars = root.TryGetProperty("stargazers_count", out var s) ? s.GetInt32() : 0;
            var topics = root.TryGetProperty("topics", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Array
                ? t.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList()
                : new List<string>();
            var license = root.TryGetProperty("license", out var lic) && lic.ValueKind == System.Text.Json.JsonValueKind.Object && lic.TryGetProperty("spdx_id", out var spdx)
                ? spdx.GetString()
                : null;

            var (category, _) = GitHubClassifier.Classify(name, description, topics);
            var package = new Package
            {
                Id = PackageMetadata.NormalizeId("github", packageId),
                Source = PackageSourceKind.GitHub,
                PackageId = packageId,
                Name = name,
                Publisher = owner ?? "GitHub",
                Description = description,
                ShortDescription = PackageMetadata.Summarize(description),
                RepositoryUrl = $"https://github.com/{packageId}",
                HomepageUrl = root.TryGetProperty("homepage", out var h) && !string.IsNullOrWhiteSpace(h.GetString())
                    ? h.GetString()
                    : $"https://github.com/{packageId}",
                License = license,
                Category = category,
                Tags = topics,
                Popularity = Math.Min(100, Math.Log10(Math.Max(1, stars)) * 16),
                InstallerFormat = InstallerFormat.Exe,
                IsOfficial = true,
            };

            await EnrichWithLatestReleaseAsync(client, package, ct).ConfigureAwait(false);
            return package;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "GitHub details failed for {Repo}", packageId);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read GitHub details for {Repo}", packageId);
            return null;
        }
    }

    private async Task EnrichWithLatestReleaseAsync(HttpClient client, Package package, CancellationToken ct)
    {
        using var response = await client.GetAsync($"https://api.github.com/repos/{package.PackageId}/releases?per_page=10", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return;

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return;

        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var assets = release.TryGetProperty("assets", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Array
                ? a.EnumerateArray().ToList()
                : new List<System.Text.Json.JsonElement>();
            if (assets.Count == 0) continue;

            var best = GitHubClassifier.PickInstaller(assets, PackageMetadata.HostArchitecture);
            if (best is null) continue;

            package.Version = release.TryGetProperty("tag_name", out var tag) ? (tag.GetString() ?? string.Empty).TrimStart('v', 'V') : package.Version;
            package.ReleaseNotes = release.TryGetProperty("body", out var body) ? PackageMetadata.Summarize(body.GetString(), 4000) : null;
            package.ReleaseNotesUrl = release.TryGetProperty("html_url", out var html) ? html.GetString() : null;
            package.PublishedAt = release.TryGetProperty("published_at", out var pub) && DateTimeOffset.TryParse(pub.GetString(), out var publishedAt) ? publishedAt : null;
            package.DownloadUrl = best.Url;
            package.DownloadSize = best.Size;
            package.Sha256 = best.Sha256;
            package.Architecture = best.Architecture;
            package.InstallerFormat = best.Format;
            package.UpdatedAt = package.PublishedAt;
            return;
        }
    }

    public async Task<IReadOnlyList<string>> GetVersionsAsync(string packageId, CancellationToken ct = default)
    {
        try
        {
            var client = CreateClient();
            var json = await client.GetStringAsync($"https://api.github.com/repos/{packageId}/releases?per_page=30", ct).ConfigureAwait(false);
            using var document = System.Text.Json.JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return [];
            return document.RootElement.EnumerateArray()
                .Where(r => !(r.TryGetProperty("draft", out var d) && d.GetBoolean()))
                .Select(r => r.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? string.Empty).TrimStart('v', 'V') : string.Empty)
                .Where(v => v.Length > 0)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GitHub versions failed");
            return [];
        }
    }

    public Task<InstallRequest> PrepareInstallAsync(InstallRequest request, CancellationToken ct = default) => Task.FromResult(request);

    /// <summary>
    /// GitHub installs are handled by the shared installer engine: the release asset is
    /// downloaded, hash-checked when a digest exists, signature-checked, then launched.
    /// </summary>
    public Task<InstallResult> InstallAsync(InstallRequest request, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        progress.Report(new InstallProgress(0, "Delegating to installer"));
        return Task.FromResult(InstallResult.Fail(
            "GitHub release assets are installed through the signed installer pipeline. Use the Install action on the details page so the download can be verified first."));
    }

    public Task<InstallResult> UninstallAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default) =>
        Task.FromResult(InstallResult.Fail("GitHub releases are not registered with an uninstaller. Remove the installed copy from the Installed page or its own uninstall entry."));

    public async Task<IReadOnlyList<Package>> GetFeaturedAsync(CancellationToken ct = default)
    {
        string[] featured = ["microsoft/PowerToys", "files-community/Files", "2dust/v2rayN", "ShareX/ShareX", "obsidianmd/obsidian-releases"];

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));

        var tasks = featured.Select(async repo =>
        {
            try
            {
                using var perItem = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                perItem.CancelAfter(TimeSpan.FromSeconds(12));
                return await GetDetailsAsync(repo, perItem.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Featured lookup failed for {Repo}", repo);
                return null;
            }
        }).ToList();

        var resolved = await Task.WhenAll(tasks).ConfigureAwait(false);
        return resolved.Where(p => p is not null).Select(p => p!).ToList();
    }
}
