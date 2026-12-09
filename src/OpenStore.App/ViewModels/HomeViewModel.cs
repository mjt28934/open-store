using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Data;
using OpenStore.Core.Inventory;
using OpenStore.Core.Models;
using OpenStore.Core.Services;
using OpenStore.Core.Updates;

namespace OpenStore.App.ViewModels;
/// <summary>
/// Home dashboard. Everything shown is loaded from live sources or local inventory; when a
/// source cannot be reached the section hides instead of showing placeholder apps.
/// </summary>
public sealed partial class HomeViewModel : PageViewModel
{
    private readonly PackageCatalog _catalog;
    private readonly InstalledAppScanner _scanner;
    private readonly UpdateScanner _updateScanner;
    private readonly IconService _icons;
    private readonly AppIconExtractor _iconExtractor;
    private readonly ShelfCache _shelfCache;
    private readonly OperationService _operations;
    private readonly NavigationService _navigation;
    private readonly SettingsService _settings;
    private readonly ILogger<HomeViewModel> _logger;

    public HomeViewModel(
        PackageCatalog catalog,
        InstalledAppScanner scanner,
        UpdateScanner updateScanner,
        CatalogRepository repository,
        IconService icons,
        AppIconExtractor iconExtractor,
        ShelfCache shelfCache,
        OperationService operations,
        NavigationService navigation,
        SettingsService settings,
        ILogger<HomeViewModel> logger)
    {
        _catalog = catalog;
        _scanner = scanner;
        _updateScanner = updateScanner;
        _icons = icons;
        _iconExtractor = iconExtractor;
        _shelfCache = shelfCache;
        _operations = operations;
        _navigation = navigation;
        _settings = settings;
        _logger = logger;

        _operations.OperationCompleted += (_, _) => RunOnUiThread(() => _ = RefreshInstalledSectionsAsync());
    }

    public string Greeting { get; private set; } = "Welcome";

    public ObservableCollection<Package> Featured { get; } = new();
    public ObservableCollection<Package> Popular { get; } = new();
    public ObservableCollection<AppUpdate> Updates { get; } = new();
    public ObservableCollection<InstalledApp> TopInstalled { get; } = new();

    [ObservableProperty]
    private string _installedSummary = "Scanning installed software...";

    [ObservableProperty]
    private string _updatesSummary = "Checking for updates...";

    [ObservableProperty]
    private bool _hasUpdates;

    [ObservableProperty]
    private bool _hasFeatured;

    [ObservableProperty]
    private bool _hasPopular;

    [ObservableProperty]
    private bool _isFeaturedLoading = true;

    [ObservableProperty]
    private bool _hasInstalled;

    [ObservableProperty]
    private string? _lastScanText;

    [ObservableProperty]
    private string? _lastCatalogText;

    [ObservableProperty]
    private string? _catalogNotice;

    public override async Task InitializeAsync()
    {
        var hour = DateTime.Now.Hour;
        Greeting = hour < 12 ? "Good morning" : hour < 18 ? "Good afternoon" : "Good evening";
        OnPropertyChanged(nameof(Greeting));

        if (_settings.Current.ShowWelcomeOnStartup)
        {
            await _settings.UpdateAsync(s => s.ShowWelcomeOnStartup = false);
        }

        // Paint the previous inventory immediately when one exists, then refresh.
        var snapshot = _scanner.LastSnapshot(includePackageManagers: true);
        if (snapshot is { Count: > 0 })
        {
            PopulateInstalled(snapshot, fromCache: true);
        }

        // The three sections load independently: a slow source must not block the others.
        var installed = LoadInstalledAsync();
        var featured = LoadFeaturedAsync();
        var updates = LoadUpdatesAsync();
        await Task.WhenAll(installed, featured, updates).ConfigureAwait(true);
    }

    private async Task LoadInstalledAsync()
    {
        var progress = new Progress<string>(message => InstalledSummary = message);
        try
        {
            var apps = await _scanner.ScanAsync(true, progress).ConfigureAwait(true);
            PopulateInstalled(apps, fromCache: false);
            await _iconExtractor.EnsureIconsAsync(apps, 12).ConfigureAwait(true);
            RefreshInstalledIcons();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Installed scan failed on Home");
            InstalledSummary = TopInstalled.Count > 0
                ? $"{TopInstalled.Count} applications installed"
                : "Could not read installed software";
            HasInstalled = TopInstalled.Count > 0;
        }
    }

    /// <summary>Re-publishes the rows after icon paths are filled in on the same instances.</summary>
    private void RefreshInstalledIcons()
    {
        var rows = TopInstalled.ToList();
        TopInstalled.Clear();
        foreach (var row in rows) TopInstalled.Add(row);
    }

    private void PopulateInstalled(IReadOnlyList<InstalledApp> apps, bool fromCache)
    {
        TopInstalled.Clear();
        foreach (var app in apps.Take(8)) TopInstalled.Add(app);

        InstalledSummary = apps.Count switch
        {
            0 => "No applications detected",
            1 => "1 application installed",
            _ => $"{apps.Count} applications installed"
        };
        HasInstalled = apps.Count > 0;
        LastScanText = fromCache ? "Showing the last scan" : $"Updated {DateTime.Now:t}";
    }

    private async Task RefreshInstalledSectionsAsync()
    {
        try
        {
            await LoadInstalledAsync();
            await LoadUpdatesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Home refresh failed");
        }
    }

    private async Task LoadFeaturedAsync()
    {
        // Paint the last real shelf first: resolving it live can take half a minute on a cold
        // package manager index, and an empty dashboard is worse than a slightly old one.
        if (Featured.Count == 0)
        {
            var cached = await _shelfCache.ReadAsync().ConfigureAwait(true);
            if (cached is not null)
            {
                foreach (var package in cached.Featured.Take(10)) Featured.Add(package);
                foreach (var package in cached.Popular) Popular.Add(package);
                HasFeatured = Featured.Count > 0;
                HasPopular = Popular.Count > 0;
                LastCatalogText = $"Showing the catalog from {cached.SavedAt.ToLocalTime():g}";
            }
        }

        IsFeaturedLoading = true;
        try
        {
            var featured = await _catalog.GetFeaturedAsync().ConfigureAwait(true);

            if (featured.Count > 0)
            {
                Featured.Clear();
                foreach (var package in featured.Take(10)) Featured.Add(package);
            }
            HasFeatured = Featured.Count > 0;

            // The Popular shelf reuses these WinGet results instead of repeating the lookups.
            var wingetShelf = featured.Where(p => p.Source == PackageSourceKind.WinGet).ToList();
            var popular = await _catalog.GetPopularAsync(8, wingetShelf).ConfigureAwait(true);
            if (popular.Count > 0)
            {
                Popular.Clear();
                foreach (var package in popular) Popular.Add(package);
            }
            HasPopular = Popular.Count > 0;

            if (HasFeatured)
            {
                _ = _shelfCache.WriteAsync(Featured, Popular);
                LastCatalogText = $"Updated {DateTime.Now:t}";
            }

            CatalogNotice = Featured.Count == 0 && Popular.Count == 0
                ? "No package source returned a catalog. Check your connection on the Sources page."
                : null;

            await LoadIconsAsync(Featured.Concat(Popular)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Featured load failed on Home");
            CatalogNotice = HasFeatured ? null : "The catalog could not be loaded right now.";
        }
        finally
        {
            IsFeaturedLoading = false;
        }
    }

    private static string Zen(DateTime now) => $"Updated {now:t}";

    private async Task LoadIconsAsync(IEnumerable<Package> packages)
    {
        var pending = packages.Where(p => p.IconPath is null).Take(12).ToList();
        var tasks = pending.Select(async package =>
        {
            try
            {
                var path = await _icons.EnsureIconAsync(package).ConfigureAwait(true);
                if (path is not null) package.IconPath = path;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Icon fetch failed for {Id}", package.PackageId);
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(true);
    }

    private async Task LoadUpdatesAsync()
    {
        try
        {
            var updates = await _updateScanner.ScanAsync().ConfigureAwait(true);
            Updates.Clear();
            foreach (var update in updates.Take(5)) Updates.Add(update);
            HasUpdates = updates.Count > 0;
            UpdatesSummary = updates.Count == 0
                ? "Everything is up to date"
                : $"{updates.Count} update{(updates.Count == 1 ? "" : "s")} available";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update scan failed on Home");
            UpdatesSummary = "Could not check for updates";
        }
    }

    [RelayCommand]
    private async Task ApplyUpdateAsync(AppUpdate? update)
    {
        if (update is null) return;
        StatusMessage = $"Updating {update.Name}...";
        var progress = new Progress<InstallProgress>(p => StatusMessage = $"{p.Stage} — {update.Name}");
        try
        {
            var result = await _operations.ApplyUpdateAsync(update, _settings.Current.PreferSilentInstall, progress);
            if (result.Success)
            {
                Updates.Remove(update);
                HasUpdates = Updates.Count > 0;
                UpdatesSummary = Updates.Count == 0
                    ? "Everything is up to date"
                    : $"{Updates.Count} update{(Updates.Count == 1 ? "" : "s")} available";
                StatusMessage = $"Updated {update.Name}";
                await LoadInstalledAsync();
            }
            else
            {
                StatusMessage = result.UserCancelled ? "Cancelled" : result.Message ?? "Update failed";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Home update failed for {Name}", update.Name);
            StatusMessage = "The update could not be applied: " + ex.Message;
        }
    }

    [RelayCommand]
    private void OpenDetails(Package? package)
    {
        if (package is null) return;
        _navigation.Navigate("details", new DetailsRequest(package.Source, package.PackageId, package.Name, package.Version));
    }

    [RelayCommand]
    private void Browse(string? route)
    {
        _navigation.Navigate(route ?? "discover");
    }

    [RelayCommand]
    private void OpenCategory(string? category)
    {
        _navigation.Navigate("discover", category);
    }

    [RelayCommand]
    private async Task InstallAsync(Package? package)
    {
        if (package is null) return;
        var result = await _operations.InstallAsync(package, _settings.Current.PreferSilentInstall, isUpdate: false);
        if (!result.Success && !result.UserCancelled)
        {
            StatusMessage = result.Message;
        }
        else
        {
            package.IsInstalled = true;
            package.InstallState = InstallState.Installed;
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        // Force a real rescan; the scanner otherwise serves its short-lived cache.
        await Task.WhenAll(
            RefreshInstalledAsync(),
            LoadFeaturedAsync(),
            LoadUpdatesAsync());
    }

    private async Task RefreshInstalledAsync()
    {
        var progress = new Progress<string>(message => InstalledSummary = message);
        try
        {
            var apps = await _scanner.ScanAsync(true, progress, force: true).ConfigureAwait(true);
            PopulateInstalled(apps, fromCache: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Manual rescan failed on Home");
        }
    }
}
