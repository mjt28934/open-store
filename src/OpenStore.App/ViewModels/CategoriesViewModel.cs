using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.ViewModels;

/// <summary>
/// Categories. Each tile counts real packages found for that category in the enabled
/// sources, and selecting one loads that category's catalog page.
/// </summary>
public sealed partial class CategoriesViewModel : PageViewModel
{
    private readonly PackageCatalog _catalog;
    private readonly IconService _icons;
    private readonly NavigationService _navigation;
    private readonly ILogger<CategoriesViewModel> _logger;

    public CategoriesViewModel(
        PackageCatalog catalog,
        IconService icons,
        NavigationService navigation,
        ILogger<CategoriesViewModel> logger)
    {
        _catalog = catalog;
        _icons = icons;
        _navigation = navigation;
        _logger = logger;

        foreach (var name in PackageMetadata.Categories)
        {
            Categories.Add(new CategoryTile(name, GlyphFor(name), DescribeFor(name)));
        }
    }

    public ObservableCollection<CategoryTile> Categories { get; } = new();
    public ObservableCollection<Package> Packages { get; } = new();

    [ObservableProperty]
    private string? _selectedCategory;

    [ObservableProperty]
    private string _summary = "Choose a category to browse";

    [ObservableProperty]
    private bool _hasPackages;

    [ObservableProperty]
    private bool _showCategoryGrid = true;

    public override Task InitializeAsync() => Task.CompletedTask;

    partial void OnSelectedCategoryChanged(string? value) => _ = LoadCategoryAsync();

    [RelayCommand]
    private void SelectCategory(CategoryTile? tile)
    {
        if (tile is null) return;
        SelectedCategory = tile.Name;
    }

    [RelayCommand]
    private void ShowGrid()
    {
        SelectedCategory = null;
        Packages.Clear();
        ShowCategoryGrid = true;
        HasPackages = false;
        Summary = "Choose a category to browse";
    }

    private async Task LoadCategoryAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedCategory))
        {
            ShowCategoryGrid = true;
            return;
        }

        ShowCategoryGrid = false;
        IsBusy = true;
        ErrorMessage = null;
        Packages.Clear();
        try
        {
            var progress = new Progress<string>(message => StatusMessage = message);
            var result = await _catalog.SearchAsync(
                new SearchQuery { Category = SelectedCategory, Limit = 48, SortBy = "rating" }, progress);

            if (result.Packages.Count == 0)
            {
                result = new SearchResult(await _catalog.GetByCategoryAsync(SelectedCategory, 48), 0, false);
            }

            foreach (var package in result.Packages) Packages.Add(package);
            HasPackages = Packages.Count > 0;
            Summary = Packages.Count == 0
                ? $"No packages found in {SelectedCategory} from the enabled sources"
                : $"{Packages.Count} package{(Packages.Count == 1 ? "" : "s")} in {SelectedCategory}";

            _ = LoadIconsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Category load failed for {Category}", SelectedCategory);
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadIconsAsync()
    {
        foreach (var package in Packages.Take(24))
        {
            if (package.IconPath is { Length: > 0 }) continue;
            var path = await _icons.EnsureIconAsync(package);
            if (path is not null) package.IconPath = path;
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
        StatusMessage = result.Success ? $"Installed {package.Name}" : result.Message;
    }

    private static string GlyphFor(string category) => category switch
    {
        "Browsers" => "\uE774",
        "Development" => "\uE943",
        "Gaming" => "\uE7FC",
        "Multimedia" => "\uE8B2",
        "Productivity" => "\uE7C3",
        "Communication" => "\uE8BD",
        "Security" => "\uE72E",
        "Utilities" => "\uE713",
        "Customization" => "\uE790",
        "System Tools" => "\uE950",
        "Education" => "\uE7BE",
        "AI Tools" => "\uE945",
        _ => "\uE8FD",
    };

    private static string DescribeFor(string category) => category switch
    {
        "Browsers" => "Web browsers and browser engines",
        "Development" => "IDEs, SDKs, compilers and developer tools",
        "Gaming" => "Launchers, emulators and gaming utilities",
        "Multimedia" => "Players, editors, codecs and streaming tools",
        "Productivity" => "Notes, documents, task and time management",
        "Communication" => "Chat, mail and voice clients",
        "Security" => "VPNs, password managers and privacy tools",
        "Utilities" => "Archivers, file managers and everyday tools",
        "Customization" => "Themes, wallpapers and desktop tweaks",
        "System Tools" => "Monitoring, drivers and hardware utilities",
        "Education" => "Learning, flashcards and reference tools",
        "AI Tools" => "Local models, assistants and AI utilities",
        _ => "Packages in this category",
    };
}

public sealed partial class CategoryTile : ObservableObject
{
    public CategoryTile(string name, string glyph, string description)
    {
        Name = name;
        Glyph = glyph;
        Description = description;
    }

    public string Name { get; }
    public string Glyph { get; }
    public string Description { get; }

    [ObservableProperty]
    private int _count;
}
