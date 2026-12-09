using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using OpenStore.Core.Models;
using OpenStore.Core.Services;
using Xunit;

namespace OpenStore.Core.Tests;

/// <summary>
/// Paging and cross-source merging are shared by every page, so a regression here empties the
/// whole catalog. These cover the offset handling that used to skip a page on every "Load more".
/// </summary>
public sealed class PackageCatalogTests
{
    [Fact]
    public async Task Paging_returns_each_page_once_without_skipping_rows()
    {
        var source = new PagingSource(200);
        var catalog = TestCatalog.For(source);

        var seen = new List<string>();
        for (var page = 0; page < 4; page++)
        {
            var result = await catalog.SearchAsync(new SearchQuery { Limit = 20, Offset = page * 20 });
            seen.AddRange(result.Packages.Select(p => p.PackageId));
        }

        Assert.Equal(80, seen.Count);
        Assert.Equal(80, seen.Distinct().Count());
        Assert.Equal("pkg001", seen[0]);
        Assert.Equal("pkg080", seen[^1]);
    }

    [Fact]
    public async Task Catalog_asks_sources_for_the_whole_window_so_later_pages_survive_the_merge()
    {
        var source = new PagingSource(200);
        var catalog = TestCatalog.For(source);

        var first = await catalog.SearchAsync(new SearchQuery { Limit = 10, Offset = 0 });
        var second = await catalog.SearchAsync(new SearchQuery { Limit = 10, Offset = 10 });

        Assert.Equal(10, first.Packages.Count);
        Assert.Equal(10, second.Packages.Count);

        // The source must have been asked for offset + limit rows, not just limit.
        Assert.True(source.LastRequestedLimit >= 20,
            $"expected a window of at least 20, got {source.LastRequestedLimit}");
    }

    [Fact]
    public async Task Failed_source_is_reported_instead_of_looking_like_an_empty_catalog()
    {
        var catalog = TestCatalog.For(new PagingSource(20), new ThrowingSource());

        var result = await catalog.SearchAsync(new SearchQuery { Limit = 10 });

        Assert.NotEmpty(result.Packages);
        Assert.Contains(PackageSourceKind.Chocolatey, result.FailedSources);
    }

    [Fact]
    public void Merge_folds_the_same_product_from_two_sources()
    {
        var winget = new Package
        {
            Id = "winget:vlc.vlc",
            Source = PackageSourceKind.WinGet,
            PackageId = "VideoLAN.VLC",
            Name = "VLC media player",
            Version = "3.0.24",
        };
        var choco = new Package
        {
            Id = "chocolatey:vlc",
            Source = PackageSourceKind.Chocolatey,
            PackageId = "vlc",
            Name = "VLC",
            Version = "3.0.21",
        };

        var merged = PackageCatalog.MergeAcrossSources([winget, choco]);

        var single = Assert.Single(merged);
        Assert.Equal(PackageSourceKind.WinGet, single.Source);
        Assert.NotNull(single.AlternateSources);
        Assert.Contains(single.AlternateSources!, a => a.Contains("Chocolatey", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Merge_keeps_distinct_products_apart()
    {
        var a = new Package { Id = "a", Source = PackageSourceKind.WinGet, PackageId = "A.One", Name = "Alpha", Version = "1" };
        var b = new Package { Id = "b", Source = PackageSourceKind.WinGet, PackageId = "B.Two", Name = "Beta", Version = "2" };

        Assert.Equal(2, PackageCatalog.MergeAcrossSources([a, b]).Count);
    }

    [Fact]
    public async Task Partial_snapshots_paint_results_and_the_final_page_stays_complete()
    {
        var catalog = TestCatalog.For(new PagingSource(200));
        var capture = new SnapshotCapture();

        var result = await catalog.SearchAsync(new SearchQuery { Limit = 20 }, partial: capture);

        Assert.NotEmpty(capture.Snapshots);
        Assert.Equal(result.Packages.Count, capture.Snapshots[^1].Count);
        Assert.Equal(20, result.Packages.Count);
        Assert.Equal("pkg001", result.Packages[0].PackageId);
    }

    private sealed class SnapshotCapture : IProgress<IReadOnlyList<Package>>
    {
        public List<IReadOnlyList<Package>> Snapshots { get; } = new();

        public void Report(IReadOnlyList<Package> value)
        {
            lock (Snapshots) Snapshots.Add(value);
        }
    }

    private sealed class PagingSource : PackageSourceStub
    {
        private readonly int _count;

        public PagingSource(int count) => _count = count;

        public override PackageSourceKind Kind => PackageSourceKind.WinGet;
        public override string DisplayName => "WinGet";

        public int LastRequestedLimit { get; private set; }

        public override Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
        {
            LastRequestedLimit = query.Limit;
            var packages = Enumerable.Range(1, _count)
                .Skip(query.Offset)
                .Take(query.Limit)
                .Select(i => new Package
                {
                    Id = $"winget:pkg{i:000}",
                    Source = PackageSourceKind.WinGet,
                    PackageId = $"pkg{i:000}",
                    Name = $"Package {i:000}",
                    Version = "1.0",
                })
                .ToList();

            return Task.FromResult(new SearchResult(packages, _count, query.Offset + packages.Count < _count));
        }
    }

    private sealed class ThrowingSource : PackageSourceStub
    {
        public override PackageSourceKind Kind => PackageSourceKind.Chocolatey;
        public override string DisplayName => "Chocolatey";

        public override Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default) =>
            throw new HttpRequestException("feed unreachable");
    }

    private abstract class PackageSourceStub : IPackageSource
    {
        public abstract PackageSourceKind Kind { get; }
        public abstract string DisplayName { get; }

        public abstract Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default);

        public virtual Task<SourceInfo> GetStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new SourceInfo { Kind = Kind, Name = DisplayName, IsEnabled = true, IsAvailable = true });

        public virtual Task<Package?> GetDetailsAsync(string packageId, CancellationToken ct = default) =>
            Task.FromResult<Package?>(null);

        public virtual Task<IReadOnlyList<string>> GetVersionsAsync(string packageId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public virtual Task<InstallRequest> PrepareInstallAsync(InstallRequest request, CancellationToken ct = default) =>
            Task.FromResult(request);

        public virtual Task<InstallResult> InstallAsync(InstallRequest request, IProgress<InstallProgress> progress, CancellationToken ct = default) =>
            Task.FromResult(InstallResult.Ok("done"));

        public virtual Task<InstallResult> UninstallAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default) =>
            Task.FromResult(InstallResult.Ok("done"));

        public virtual Task<IReadOnlyList<Package>> GetFeaturedAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Package>>([]);
    }
}

/// <summary>Builds a catalog over stub sources with settings that enable every source.</summary>
internal static class TestCatalog
{
    public static PackageCatalog For(params IPackageSource[] sources)
    {
        var settings = new SettingsService(NullLogger<SettingsService>.Instance);
        settings.Current.EnableWinGet = true;
        settings.Current.EnableMicrosoftStore = true;
        settings.Current.EnableChocolatey = true;
        settings.Current.EnableGitHub = true;
        settings.Current.EnableScoop = true;

        return new PackageCatalog(sources, settings, NullLogger<PackageCatalog>.Instance);
    }
}
