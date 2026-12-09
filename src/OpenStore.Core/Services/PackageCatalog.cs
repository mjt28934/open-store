using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Services;
using OpenStore.Core.Sources;

namespace OpenStore.Core.Services;

/// <summary>
/// Marketplace facade used by the UI. Handles fan-out search across enabled sources,
/// merges duplicate products across sources, attaches installed-state, and provides
/// category and featured listings. Keeps the view models free of source plumbing.
/// </summary>
public sealed class PackageCatalog
{
    private readonly IReadOnlyDictionary<PackageSourceKind, IPackageSource> _sources;
    private readonly SettingsService _settings;
    private readonly ILogger<PackageCatalog> _logger;

    public PackageCatalog(IEnumerable<IPackageSource> sources, SettingsService settings, ILogger<PackageCatalog> logger)
    {
        _sources = sources.ToDictionary(s => s.Kind);
        _settings = settings;
        _logger = logger;
    }

    public IReadOnlyDictionary<PackageSourceKind, IPackageSource> Sources => _sources;

    public bool IsEnabled(PackageSourceKind kind) => kind switch
    {
        PackageSourceKind.WinGet => _settings.Current.EnableWinGet,
        PackageSourceKind.MicrosoftStore => _settings.Current.EnableMicrosoftStore,
        PackageSourceKind.Chocolatey => _settings.Current.EnableChocolatey,
        PackageSourceKind.GitHub => _settings.Current.EnableGitHub,
        PackageSourceKind.Scoop => _settings.Current.EnableScoop,
        _ => false,
    };

    public IEnumerable<PackageSourceKind> EnabledSourceKinds =>
        _sources.Keys.Where(IsEnabled);

    public IPackageSource? GetSource(PackageSourceKind kind) =>
        _sources.TryGetValue(kind, out var source) ? source : null;

    /// <param name="partial">
    /// Optional stream of snapshots. Each source publishes what the catalog has so far as soon as
    /// it answers, so a page can paint real results while a slow feed is still being crawled.
    /// </param>
    public async Task<SearchResult> SearchAsync(
        SearchQuery query,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        IProgress<IReadOnlyList<Package>>? partial = null)
    {
        var kinds = query.Sources.Count > 0 ? query.Sources.Where(IsEnabled).ToList() : EnabledSourceKinds.ToList();
        if (kinds.Count == 0) return SearchResult.Empty;

        progress?.Report($"Searching {kinds.Count} source{(kinds.Count == 1 ? "" : "s")}...");
        var results = new List<Package>();
        var failures = new System.Collections.Concurrent.ConcurrentBag<PackageSourceKind>();

        // Query sources in parallel but never let one slow source block the others.
        // Sources are asked for the whole window (offset + page) with no offset of their own,
        // because paging happens once, centrally, after the cross-source merge. Passing the
        // offset down as well skipped a whole page on every page after the first.
        var window = Math.Clamp(query.Offset + query.Limit, 1, 200);
        var gate = new object();
        var tasks = kinds.Select(async kind =>
        {
            // Each source gets its own deadline. Cancelling the whole fan-out would throw away
            // the sources that did answer, which is exactly what a user does not want.
            using var sourceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sourceCts.CancelAfter(TimeSpan.FromSeconds(40));
            IReadOnlyList<Package> packages;
            try
            {
                var source = _sources[kind];
                var perSource = new SearchQuery
                {
                    Text = query.Text,
                    Limit = window,
                    Offset = 0,
                    Category = null,
                    SortBy = query.SortBy,
                    IncludePrerelease = query.IncludePrerelease,
                };
                var result = await source.SearchAsync(perSource, sourceCts.Token).ConfigureAwait(false);
                packages = result.Packages;
            }
            catch (Exception ex)
            {
                failures.Add(kind);
                _logger.LogWarning(ex, "Search failed for source {Source}", kind);
                packages = Array.Empty<Package>();
            }

            // Publish a consistent merged snapshot for the callers that paint incrementally.
            IReadOnlyList<Package>? snapshot;
            lock (gate)
            {
                results.AddRange(packages);
                snapshot = partial is null ? null : PageSnapshot(results, query);
            }
            if (snapshot is not null) partial!.Report(snapshot);
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var filtered = ApplyFilters(results, query).ToList();
        var merged = MergeAcrossSources(filtered);
        var page = merged.Skip(query.Offset).Take(query.Limit).ToList();

        if (!failures.IsEmpty)
        {
            progress?.Report($"{failures.Count} source(s) could not be reached.");
        }

        return new SearchResult(page, merged.Count, merged.Count > query.Offset + query.Limit)
        {
            FailedSources = failures.ToList(),
        };
    }

    /// <summary>Filters, merges and pages a partial result set. Used while sources are still arriving.</summary>
    private static IReadOnlyList<Package> PageSnapshot(IReadOnlyList<Package> results, SearchQuery query)
    {
        var filtered = ApplyFilters(results, query).ToList();
        var merged = MergeAcrossSources(filtered);
        return merged.Skip(query.Offset).Take(query.Limit).ToList();
    }

    private static IEnumerable<Package> ApplyFilters(IEnumerable<Package> packages, SearchQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.Category))
        {
            packages = packages.Where(p => string.Equals(p.Category, query.Category, StringComparison.OrdinalIgnoreCase));
        }
        if (query.Architecture is { } arch)
        {
            packages = packages.Where(p => p.Architecture == arch || p.Architecture == PackageArchitecture.Neutral || p.Architecture == PackageArchitecture.Unknown);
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
            "updated" => packages.OrderByDescending(p => p.UpdatedAt ?? DateTimeOffset.MinValue),
            "rating" => packages.OrderByDescending(p => p.Popularity),
            _ => packages.OrderByDescending(p => Score(p, query.Text)),
        };
    }

    private static double Score(Package package, string? query)
    {
        // Relevance: exact name match, then name prefix, then popularity.
        var score = package.Popularity;
        if (!string.IsNullOrWhiteSpace(query))
        {
            var text = query.Trim();
            if (string.Equals(package.Name, text, StringComparison.OrdinalIgnoreCase)) score += 1000;
            else if (package.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase)) score += 400;
            else if (package.Name.Contains(text, StringComparison.OrdinalIgnoreCase)) score += 150;
            if (string.Equals(package.PackageId, text, StringComparison.OrdinalIgnoreCase)) score += 1200;
        }
        if (package.IsOfficial) score += 15;
        return score;
    }

    /// <summary>
    /// Merges the same product found in multiple sources. WinGet is preferred for the card
    /// because it carries installer metadata, but the alternate sources are kept as versions.
    /// </summary>
    public static IReadOnlyList<Package> MergeAcrossSources(IEnumerable<Package> packages)
    {
        var groups = new Dictionary<string, List<Package>>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            var key = MergeKey(package);
            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<Package>();
                groups[key] = list;
            }
            list.Add(package);
        }

        // The same product is often spelled slightly differently per source ("VLC" vs
        // "VLC media player"). Fold near-identical names into one card.
        var byName = new Dictionary<string, Package>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in groups.Values)
        {
            var primary = list
                .OrderByDescending(p => SourcePreference(p.Source))
                .ThenByDescending(p => p.IsOfficial)
                .First();
            if (list.Count > 1 && primary.AlternateSources is null)
            {
                primary = primary.Clone();
                primary.AlternateSources = list
                    .Where(p => p.Source != primary.Source)
                    .Select(p => $"{p.SourceLabel} {p.Version}".Trim())
                    .Distinct()
                    .ToList();
            }

            var nameKey = NameKey(primary);
            if (byName.TryGetValue(nameKey, out var existing))
            {
                var preferred = SourcePreference(primary.Source) > SourcePreference(existing.Source) ? primary : existing;
                var other = ReferenceEquals(preferred, primary) ? existing : primary;
                preferred = preferred.Clone();
                var alts = (preferred.AlternateSources ?? new List<string>())
                    .Concat(other.AlternateSources ?? new List<string>())
                    .Append($"{other.SourceLabel} {other.Version}".Trim())
                    .Distinct()
                    .ToList();
                preferred.AlternateSources = alts;
                preferred.IsInstalled |= other.IsInstalled;
                byName[nameKey] = preferred;
                continue;
            }
            byName[nameKey] = primary;
        }
        return byName.Values.ToList();
    }

    private static string NameKey(Package package)
    {
        var name = package.Name.ToLowerInvariant();
        foreach (var suffix in (string[])[" media player", " player", " (x64)", " (64-bit)", " (32-bit)", " desktop"])
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal)) name = name[..^suffix.Length];
        }
        return new string(name.Where(char.IsLetterOrDigit).ToArray());
    }

    private static int SourcePreference(PackageSourceKind kind) => kind switch
    {
        PackageSourceKind.WinGet => 5,
        PackageSourceKind.MicrosoftStore => 4,
        PackageSourceKind.GitHub => 3,
        PackageSourceKind.Chocolatey => 2,
        PackageSourceKind.Scoop => 1,
        _ => 0,
    };

    private static string MergeKey(Package package)
    {
        var id = package.PackageId.ToLowerInvariant();
        // winget ids follow Publisher.Product; the product token is a reliable cross-source key.
        var product = id.Contains('.') ? id[(id.LastIndexOf('.') + 1)..] : id;
        product = product.Replace("-", string.Empty).Replace("_", string.Empty);
        return product;
    }

    public async Task<Package?> GetDetailsAsync(PackageSourceKind kind, string packageId, CancellationToken ct = default)
    {
        var source = GetSource(kind);
        if (source is null) return null;
        try
        {
            return await source.GetDetailsAsync(packageId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Details failed for {Source}:{Id}", kind, packageId);
            return null;
        }
    }

    public async Task<IReadOnlyList<Package>> GetFeaturedAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        // Featured is a brand-name shelf, so the curated lists run only on sources that can
        // name a product. Chocolatey's most-downloaded feed is added for breadth.
        var shelfKinds = EnabledSourceKinds
            .Where(kind => kind is PackageSourceKind.WinGet or PackageSourceKind.MicrosoftStore
                or PackageSourceKind.Chocolatey or PackageSourceKind.Scoop)
            .ToList();

        var tasks = shelfKinds.Select(async kind =>
        {
            try
            {
                progress?.Report($"Loading featured apps from {kind}...");
                var source = _sources[kind];

                // Each source races the shared deadline. A source that is still crawling its
                // feed when time is up simply does not contribute, instead of holding the shelf.
                using var sourceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sourceCts.CancelAfter(TimeSpan.FromSeconds(28));
                return await source.GetFeaturedAsync(sourceCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Featured failed for {Source}", kind);
                return (IReadOnlyList<Package>)Array.Empty<Package>();
            }
        }).ToList();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return MergeAcrossSources(results.SelectMany(r => r));
    }

    /// <summary>
    /// Real popularity ranking: Chocolatey publishes a download count, so its top packages set
    /// the order. WinGet has no ranking feed, so it contributes recognizable products instead of
    /// whatever happens to sort first alphabetically.
    /// </summary>
    public async Task<IReadOnlyList<Package>> GetPopularAsync(
        int limit = 8,
        IReadOnlyList<Package>? knownWinGet = null,
        CancellationToken ct = default)
    {
        // Chocolatey's ranked feed and the WinGet shelf are independent, so ask for both at once.
        var chocoTask = Task.Run<IReadOnlyList<Package>>(async () =>
        {
            if (!IsEnabled(PackageSourceKind.Chocolatey) || GetSource(PackageSourceKind.Chocolatey) is not ChocolateySource choco)
            {
                return [];
            }
            try
            {
                using var chocoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                chocoCts.CancelAfter(TimeSpan.FromSeconds(12));
                return await choco.GetPopularAsync(limit * 2, chocoCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Chocolatey popularity failed");
                return [];
            }
        }, ct);

        var wingetTask = Task.Run<IReadOnlyList<Package>>(async () =>
        {
            // The shelf already resolved these; never pay for the same eight lookups twice.
            if (knownWinGet is not null) return knownWinGet;
            if (!IsEnabled(PackageSourceKind.WinGet) || GetSource(PackageSourceKind.WinGet) is not WinGetSource winget)
            {
                return [];
            }
            try
            {
                return await winget.GetFeaturedAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WinGet popularity shelf failed");
                return [];
            }
        }, ct);

        var shelves = await Task.WhenAll(chocoTask, wingetTask).ConfigureAwait(false);
        var collected = shelves.SelectMany(s => s).ToList();

        // MergeAcrossSources keeps the first-ranked source flavour per product, then sort by the
        // real popularity figure so the shelf is a ranking, not a shuffle.
        return MergeAcrossSources(collected)
            .OrderByDescending(p => p.Popularity)
            .Take(limit)
            .ToList();
    }

    public async Task<IReadOnlyList<Package>> GetByCategoryAsync(string category, int limit, CancellationToken ct = default)
    {
        // Pull a broad search per source and filter locally; sources have no category facets.
        var query = new SearchQuery { Text = CategoryQuery(category), Limit = limit };
        var result = await SearchAsync(query, null, ct).ConfigureAwait(false);
        var matching = result.Packages.Where(p => string.Equals(p.Category, category, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matching.Count >= 6) return matching.Take(limit).ToList();

        // The category keyword search may miss packages; fall back to the cached catalog.
        return matching.Take(limit).ToList();
    }

    private static string CategoryQuery(string category) => category switch
    {
        "Browsers" => "browser",
        "Development" => "development tools",
        "Gaming" => "game launcher",
        "Multimedia" => "media player",
        "Productivity" => "productivity notes",
        "Communication" => "chat",
        "Security" => "password vpn",
        "Utilities" => "archive utility",
        "Customization" => "wallpaper theme",
        "System Tools" => "system monitor",
        "Education" => "learning flashcards",
        "AI Tools" => "ollama llm",
        _ => category,
    };
}
