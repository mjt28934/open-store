namespace OpenStore.Core.Models;

/// <summary>Library filters exposed by Discover.</summary>
public sealed record SearchQuery
{
    public string Text { get; init; } = string.Empty;
    public IReadOnlyCollection<PackageSourceKind> Sources { get; init; } = Array.Empty<PackageSourceKind>();
    public string? Category { get; init; }
    public PackageArchitecture? Architecture { get; init; }
    public string SortBy { get; init; } = "relevance";
    public int Limit { get; init; } = 40;
    public int Offset { get; init; }
    public bool IncludePrerelease { get; init; }

    public static SearchQuery Empty => new();
}

public sealed record SearchResult(IReadOnlyList<Package> Packages, int TotalCount, bool HasMore)
{
    public static SearchResult Empty { get; } = new(Array.Empty<Package>(), 0, false);

    /// <summary>Sources that were queried but did not answer, so the UI can say so.</summary>
    public IReadOnlyList<PackageSourceKind> FailedSources { get; init; } = Array.Empty<PackageSourceKind>();
}
