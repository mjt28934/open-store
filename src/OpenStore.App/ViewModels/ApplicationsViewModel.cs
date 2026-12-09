using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Internal;
using OpenStore.Core.Inventory;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.ViewModels;

/// <summary>
/// Browse the whole catalog without typing a query. Streams results from every enabled
/// source in pages and lets the user switch source and category.
/// </summary>
public sealed partial class ApplicationsViewModel : PageViewModel
{
    private readonly PackageCatalog _catalog;
    private readonly IconService _icons;
    private readonly NavigationService _navigation;
    private readonly ILogger<ApplicationsViewModel> _logger;

    private int _page;
    private int _loaded;

    public ApplicationsViewModel(
        PackageCatalog catalog,
        IconService icons,
        NavigationService navigation,
        ILogger<ApplicationsViewModel> logger)
    {
        _catalog = catalog;
        _icons = icons;
        _navigation = navigation;
        _logger = logger;

        Sources = new ObservableCollection<string> { "All sources", "WinGet", "Microsoft Store", "Chocolatey", "GitHub", "Scoop" };
        Categories = new ObservableCollection<string> { "All categories" };
        foreach (var category in PackageMetadata.Categories) Categories.Add(category);
    }

    public ObservableCollection<Package> Packages { get; } = new();
    public ObservableCollection<string> Sources { get; }
    public ObservableCollection<string> Categories { get; }

    [ObservableProperty]
    private string _selectedSource = "All sources";

    [ObservableProperty]
    private string _selectedCategory = "All categories";

    [ObservableProperty]
    private string _summary = "Browse every package source on this PC";

    [ObservableProperty]
    private bool _hasResults;

    [ObservableProperty]
    private bool _showEmptyState;

    [ObservableProperty]
    private bool _canLoadMore;

    public override async Task InitializeAsync()
    {
        if (Packages.Count == 0) await LoadFirstPageAsync();
    }

    partial void OnSelectedSourceChanged(string value) => _ = LoadFirstPageAsync();

    partial void OnSelectedCategoryChanged(string value) => _ = LoadFirstPageAsync();

    [RelayCommand]
    private async Task LoadFirstPageAsync()
    {
        _page = 0;
        _loaded = 0;
        Packages.Clear();
        await LoadPageAsync(append: false);
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (!CanLoadMore) return;
        await LoadPageAsync(append: true);
    }

    private async Task LoadPageAsync(bool append)
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var sources = new List<PackageSourceKind>();
            if (SelectedSource != "All sources")
            {
                var label = SelectedSource;
                var kind = Enum.GetValues<PackageSourceKind>()
                    .FirstOrDefault(k => string.Equals(KindLabel(k), label, StringComparison.OrdinalIgnoreCase));
                if (kind != PackageSourceKind.Manual) sources.Add(kind);
            }

            var query = new SearchQuery
            {
                Sources = sources,
                Category = SelectedCategory == "All categories" ? null : SelectedCategory,
                Limit = 40,
                Offset = _page * 40,
                SortBy = "rating",
            };

            var progress = new Progress<string>(message => StatusMessage = message);

            // Paint each source's real results as they arrive. Chocolatey and Scoop can take
            // tens of seconds on a cold index, and a blank grid the whole time looks broken.
            var partial = append
                ? null
                : new Progress<IReadOnlyList<Package>>(snapshot =>
                {
                    if (snapshot.Count == 0) return;
                    Packages.Clear();
                    foreach (var package in snapshot) Packages.Add(package);
                    HasResults = true;
                    ShowEmptyState = false;
                    Summary = $"{Packages.Count} application{(Packages.Count == 1 ? "" : "s")} loaded";
                });

            var result = await _catalog.SearchAsync(query, progress, default, partial);
            if (!append) Packages.Clear();
            foreach (var package in result.Packages) Packages.Add(package);

            _loaded += result.Packages.Count;
            _page++;
            CanLoadMore = result.HasMore;
            HasResults = Packages.Count > 0;
            ShowEmptyState = !HasResults;
            Summary = HasResults
                ? $"{Packages.Count} application{(Packages.Count == 1 ? "" : "s")} loaded"
                : SelectedCategory != "All categories"
                    ? $"No applications in {SelectedCategory} came back from the selected sources"
                    : "The selected sources returned no applications";

            if (!append) _ = LoadIconsAsync(result.Packages);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Applications browse failed");
            ErrorMessage = ex.Message;
            ShowEmptyState = Packages.Count == 0;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string KindLabel(PackageSourceKind kind) => kind switch
    {
        PackageSourceKind.MicrosoftStore => "Microsoft Store",
        _ => kind.ToString(),
    };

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
        StatusMessage = result.Success ? $"Installed {package.Name}" : result.Message;
    }

    private async Task LoadIconsAsync(IEnumerable<Package> packages)
    {
        foreach (var package in packages.Take(24))
        {
            if (package.IconPath is { Length: > 0 }) continue;
            var path = await _icons.EnsureIconAsync(package);
            if (path is not null) package.IconPath = path;
        }
    }
}
