using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.ViewModels;

/// <summary>
/// Library view: searches every enabled source, filters by source/category/sort, and pages
/// through results. Results are live catalog data; nothing is prefilled with fake entries.
/// </summary>
public sealed partial class DiscoverViewModel : PageViewModel
{
    private readonly PackageCatalog _catalog;
    private readonly SettingsService _settings;
    private readonly IconService _icons;
    private readonly NavigationService _navigation;
    private readonly ILogger<DiscoverViewModel> _logger;

    private CancellationTokenSource? _searchCts;
    private int _page;
    private bool _loadingMore;

    public DiscoverViewModel(
        PackageCatalog catalog,
        SettingsService settings,
        IconService icons,
        NavigationService navigation,
        ILogger<DiscoverViewModel> logger)
    {
        _catalog = catalog;
        _settings = settings;
        _icons = icons;
        _navigation = navigation;
        _logger = logger;

        AvailableSources = new ObservableCollection<SourceFilter>
        {
            new(PackageSourceKind.WinGet, "WinGet"),
            new(PackageSourceKind.MicrosoftStore, "Microsoft Store"),
            new(PackageSourceKind.Chocolatey, "Chocolatey"),
            new(PackageSourceKind.GitHub, "GitHub"),
            new(PackageSourceKind.Scoop, "Scoop"),
        };

        SortOptions = new ObservableCollection<string> { "Relevance", "Name", "Recently updated", "Popularity" };
        Categories = new ObservableCollection<string> { "All categories" };
        foreach (var category in PackageMetadata.Categories) Categories.Add(category);
    }

    public ObservableCollection<Package> Results { get; } = new();
    public ObservableCollection<SourceFilter> AvailableSources { get; }
    public ObservableCollection<string> SortOptions { get; }
    public ObservableCollection<string> Categories { get; }

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _selectedSort = "Relevance";

    [ObservableProperty]
    private string _selectedCategory = "All categories";

    [ObservableProperty]
    private string? _activeSource;

    [ObservableProperty]
    private string _resultSummary = "Search across the package managers on this PC";

    [ObservableProperty]
    private bool _hasResults;

    [ObservableProperty]
    private bool _canLoadMore;

    [ObservableProperty]
    private bool _showEmptyState;

    [ObservableProperty]
    private string _emptyTitle = "Search for software";

    [ObservableProperty]
    private string _emptyDescription = "Try an app name such as \"VLC\", \"Firefox\" or \"7-Zip\", or browse a category.";

    public bool HasActiveFilters => !string.IsNullOrWhiteSpace(SearchText) ||
                                    SelectedCategory != "All categories" ||
                                    ActiveSource is not null;

    /// <summary>True while a search is running and there is still nothing on screen to look at.</summary>
    public bool ShowRunningHint => IsBusy && Results.Count == 0;

    protected override void BusyChanged(bool isBusy) => OnPropertyChanged(nameof(ShowRunningHint));

    public override async Task InitializeAsync()
    {
        // An empty query is not a search. Landing here with no text and no filter shows the
        // prompt instead of asking five package managers for everything they have.
        if (Results.Count > 0) return;
        if (HasSearchInput) await SearchAsync();
        else ShowLandingPrompt();
    }

    private bool HasSearchInput =>
        !string.IsNullOrWhiteSpace(SearchText) ||
        SelectedCategory != "All categories" ||
        ActiveSource is not null ||
        AvailableSources.Any(s => s.IsSelected);

    private void ShowLandingPrompt()
    {
        Results.Clear();
        HasResults = false;
        CanLoadMore = false;
        ShowEmptyState = true;
        EmptyTitle = "Search for software";
        EmptyDescription = "Search by name, or pick a source chip or a category to browse the catalog. Every result comes from a live package manager on this PC.";
        ResultSummary = "Search across the package managers on this PC";
    }

    /// <summary>Called by the shell when the user submits a global search.</summary>
    public void SetInitialQuery(string text)
    {
        SearchText = text;
        _ = SearchAsync();
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        DebouncedSearch();
    }

    partial void OnSelectedSortChanged(string value) => _ = SearchAsync();

    partial void OnSelectedCategoryChanged(string value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        _ = SearchAsync();
    }

    [RelayCommand]
    private void ToggleSource(SourceFilter? filter)
    {
        if (filter is null) return;
        foreach (var source in AvailableSources) source.IsSelected = false;
        filter.IsSelected = true;
        ActiveSource = filter.Kind.ToString();
        _ = SearchAsync();
    }

    [RelayCommand]
    private void ClearSources()
    {
        foreach (var source in AvailableSources) source.IsSelected = false;
        ActiveSource = null;
        _ = SearchAsync();
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SearchText = string.Empty;
        SelectedCategory = "All categories";
        ActiveSource = null;
        foreach (var source in AvailableSources) source.IsSelected = false;
        _ = SearchAsync();
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (_loadingMore || !CanLoadMore) return;
        _loadingMore = true;
        try
        {
            await PerformSearchAsync(_page + 1, append: true);
        }
        finally
        {
            _loadingMore = false;
        }
    }

    [RelayCommand]
    private void OpenDetails(Package? package)
    {
        if (package is null) return;
        _navigation.Navigate("details", new DetailsRequest(package.Source, package.PackageId, package.Name, package.Version));
    }

    [RelayCommand]
    private async Task InstallAsync(Package? package)
    {
        if (package is null) return;
        var result = await PackageActions.InstallAsync(package);
        StatusMessage = result.Success ? $"{(package.IsInstalled ? "Installed" : "Completed")} {package.Name}" : result.Message;
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        _page = 0;
        await PerformSearchAsync(0, append: false, token);
    }

    private async Task PerformSearchAsync(int page, bool append, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return;

        if (!append && !HasSearchInput)
        {
            ShowLandingPrompt();
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        // The prompt and the spinner shared the same centre; clear the prompt while a query runs.
        if (!append) ShowEmptyState = false;
        try
        {
            var query = BuildQuery(page);
            var progress = new Progress<string>(message => StatusMessage = message);

            // Show results from the sources that answer first instead of waiting for all five.
            var partial = append
                ? null
                : new Progress<IReadOnlyList<Package>>(snapshot =>
                {
                    if (snapshot.Count == 0) return;
                    Results.Clear();
                    foreach (var package in snapshot) Results.Add(package);
                    HasResults = true;
                    ShowEmptyState = false;
                    ResultSummary = $"{Results.Count} result{(Results.Count == 1 ? "" : "s")} so far";
                    OnPropertyChanged(nameof(ShowRunningHint));
                });

            var result = await _catalog.SearchAsync(query, progress, ct, partial);

            if (ct.IsCancellationRequested) return;

            if (!append)
            {
                Results.Clear();
                _page = 0;
            }

            foreach (var package in result.Packages) Results.Add(package);

            CanLoadMore = result.HasMore;
            HasResults = Results.Count > 0;
            ShowEmptyState = false;

            var failed = result.FailedSources.Count > 0
                ? $" ({string.Join(", ", result.FailedSources)} did not respond)"
                : string.Empty;

            ResultSummary = Results.Count == 0
                ? $"No matching packages{failed}"
                : result.TotalCount > Results.Count
                    ? $"Showing {Results.Count} of about {result.TotalCount} results{failed}"
                    : $"{Results.Count} result{(Results.Count == 1 ? "" : "s")}{failed}";

            if (Results.Count == 0)
            {
                EmptyTitle = string.IsNullOrWhiteSpace(SearchText) ? "Nothing came back from the sources" : "No results found";
                EmptyDescription = string.IsNullOrWhiteSpace(SearchText)
                    ? "Search by name, or pick a category and a source to narrow the catalog. If every source is timing out, check your connection and try again."
                    : "Check the spelling, try a different source filter, or search for a broader term.";
                ShowEmptyState = true;
            }

            if (!append) _ = LoadIconsAsync(result.Packages);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Discover search failed");
            ErrorMessage = ex.Message;
            if (!append) ShowEmptyState = Results.Count == 0;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private SearchQuery BuildQuery(int page)
    {
        var sources = new List<PackageSourceKind>();
        if (!string.IsNullOrWhiteSpace(ActiveSource) && Enum.TryParse<PackageSourceKind>(ActiveSource, out var kind))
        {
            sources.Add(kind);
        }
        else
        {
            foreach (var source in AvailableSources.Where(s => s.IsSelected)) sources.Add(source.Kind);
        }

        return new SearchQuery
        {
            Text = SearchText.Trim(),
            Sources = sources,
            Category = SelectedCategory == "All categories" ? null : SelectedCategory,
            SortBy = SelectedSort switch
            {
                "Name" => "name",
                "Recently updated" => "updated",
                "Popularity" => "rating",
                _ => "relevance",
            },
            Limit = 30,
            Offset = page * 30,
        };
    }

    private async Task LoadIconsAsync(IEnumerable<Package> packages)
    {
        foreach (var package in packages.Take(20))
        {
            if (package.IconPath is { Length: > 0 }) continue;
            var path = await _icons.EnsureIconAsync(package);
            if (path is not null) package.IconPath = path;
        }
    }

    private async void DebouncedSearch()
    {
        // Simple debounce: wait out fast typing before hitting five sources.
        var snapshot = SearchText;
        await Task.Delay(450);
        if (SearchText != snapshot) return;
        await SearchAsync();
    }
}

/// <summary>Selectable source chip in the Discover filter row.</summary>
public sealed partial class SourceFilter : ObservableObject
{
    public SourceFilter(PackageSourceKind kind, string label)
    {
        Kind = kind;
        Label = label;
    }

    public PackageSourceKind Kind { get; }
    public string Label { get; }

    [ObservableProperty]
    private bool _isSelected;
}
