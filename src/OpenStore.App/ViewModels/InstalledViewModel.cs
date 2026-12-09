using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Inventory;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.ViewModels;

/// <summary>Every installed application on this PC, with search, launch, uninstall and update.</summary>
public sealed partial class InstalledViewModel : PageViewModel
{
    private readonly InstalledAppScanner _scanner;
    private readonly OperationService _operations;
    private readonly NavigationService _navigation;
    private readonly ILogger<InstalledViewModel> _logger;

    private IReadOnlyList<InstalledApp> _all = Array.Empty<InstalledApp>();

    public InstalledViewModel(
        InstalledAppScanner scanner,
        OperationService operations,
        NavigationService navigation,
        ILogger<InstalledViewModel> logger)
    {
        _scanner = scanner;
        _operations = operations;
        _navigation = navigation;
        _logger = logger;

        Sources = new ObservableCollection<string> { "All sources", "WinGet", "Microsoft Store", "Chocolatey", "Scoop", "Registry" };
        _operations.OperationCompleted += OnOperationCompleted;
    }

    public ObservableCollection<InstalledApp> Apps { get; } = new();
    public ObservableCollection<string> Sources { get; }

    [ObservableProperty]
    private string _filterText = string.Empty;

    [ObservableProperty]
    private string _selectedSource = "All sources";

    [ObservableProperty]
    private string _summary = "Scanning installed software...";

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private bool _hasApps;

    [ObservableProperty]
    private long _totalSize;

    [ObservableProperty]
    private string _totalSizeText = string.Empty;

    [ObservableProperty]
    private int _updateCount;

    [ObservableProperty]
    private string? _busyAppId;

    public override Task InitializeAsync() => ScanAsync();

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    partial void OnSelectedSourceChanged(string value) => ApplyFilter();

    [RelayCommand]
    private async Task ScanAsync()
    {
        IsScanning = true;
        ErrorMessage = null;
        try
        {
            var progress = new Progress<string>(message => Summary = message);
            _all = await _scanner.ScanAsync(true, progress);
            ApplyFilter();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Installed scan failed");
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsScanning = false;
        }
    }

    private void ApplyFilter()
    {
        var text = FilterText.Trim();
        var source = SelectedSource;

        IEnumerable<InstalledApp> filtered = _all;
        if (text.Length > 0)
        {
            filtered = filtered.Where(a =>
                a.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                a.Publisher.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                (a.PackageId?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false));
        }
        if (source != "All sources")
        {
            filtered = filtered.Where(a => string.Equals(a.SourceLabel, source, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Apps.Clear();
        foreach (var app in list) Apps.Add(app);

        HasApps = list.Count > 0;
        UpdateCount = list.Count(a => a.UpdateAvailable);
        TotalSize = list.Sum(a => a.EstimatedSize ?? 0);
        TotalSizeText = TotalSize > 0 ? InstalledApp.FormatBytes(TotalSize) : "Unknown";
        Summary = list.Count == 0
            ? text.Length > 0 ? "No installed apps match that search" : "No applications detected"
            : $"{list.Count} application{(list.Count == 1 ? "" : "s")} installed";
    }

    [RelayCommand]
    private void Launch(InstalledApp? app)
    {
        if (app is null) return;
        if (!InstalledAppScanner.TryLaunch(app, _logger))
        {
            StatusMessage = $"The executable for {app.Name} could not be found. Try opening its folder instead.";
        }
    }

    [RelayCommand]
    private void OpenLocation(InstalledApp? app)
    {
        if (app is null) return;
        if (!InstalledAppScanner.TryOpenLocation(app, _logger))
        {
            StatusMessage = "No install folder is registered for this application.";
        }
    }

    [RelayCommand]
    private async Task UninstallAsync(InstalledApp? app)
    {
        if (app is null) return;

        var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
        {
            Title = $"Uninstall {app.Name}?",
            Content = new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = app.Source == InstalledSourceKind.Registry
                    ? "The application's own uninstaller will run. It may show its own prompts, and Windows may ask for administrator approval."
                    : $"The package will be removed through {app.SourceLabel}. Windows may ask for administrator approval.",
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            },
            PrimaryButtonText = "Uninstall",
            CloseButtonText = "Cancel",
            DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,
            XamlRoot = App.Services.GetService<AppWindowService>()?.Window?.Content?.XamlRoot,
        };

        var confirm = await dialog.ShowAsync();
        if (confirm != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary) return;

        BusyAppId = app.Id;
        try
        {
            var result = await _operations.UninstallAsync(app);
            if (result.Success)
            {
                _all = _all.Where(a => !ReferenceEquals(a, app) && !string.Equals(a.Id, app.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                ApplyFilter();
                StatusMessage = $"Uninstalled {app.Name}";
            }
            else if (result.UserCancelled)
            {
                StatusMessage = $"Uninstall of {app.Name} was cancelled.";
            }
            else
            {
                _logger.LogWarning("Uninstall of {Name} failed: {Message}", app.Name, result.Message);
                StatusMessage = result.Message ?? "The uninstaller did not finish.";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Uninstall of {Name} threw", app.Name);
            StatusMessage = "The uninstaller could not be started: " + ex.Message;
        }
        finally
        {
            BusyAppId = null;
        }
    }

    [RelayCommand]
    private async Task UpdateAsync(InstalledApp? app)
    {
        if (app is null || string.IsNullOrWhiteSpace(app.PackageId)) return;
        var source = app.Source switch
        {
            InstalledSourceKind.MicrosoftStore => PackageSourceKind.MicrosoftStore,
            InstalledSourceKind.Chocolatey => PackageSourceKind.Chocolatey,
            InstalledSourceKind.Scoop => PackageSourceKind.Scoop,
            _ => PackageSourceKind.WinGet,
        };

        BusyAppId = app.Id;
        try
        {
            var progress = new Progress<InstallProgress>(p => StatusMessage = p.Stage);
            var update = new OpenStore.Core.Updates.AppUpdate(
                app, app.Version, app.LatestVersion ?? app.Version, string.Empty, null, source);

            var result = await _operations.ApplyUpdateAsync(update, true, progress);
            StatusMessage = result.Success ? $"Updated {app.Name}" : result.Message ?? "Update failed";
            if (result.Success)
            {
                app.Version = update.LatestVersion;
                app.UpdateAvailable = false;
                ApplyFilter();
            }
        }
        finally
        {
            BusyAppId = null;
        }
    }

    [RelayCommand]
    private void OpenDetails(InstalledApp? app)
    {
        if (app is null) return;
        var source = app.Source switch
        {
            InstalledSourceKind.MicrosoftStore => PackageSourceKind.MicrosoftStore,
            InstalledSourceKind.Chocolatey => PackageSourceKind.Chocolatey,
            InstalledSourceKind.Scoop => PackageSourceKind.Scoop,
            InstalledSourceKind.WinGet => PackageSourceKind.WinGet,
            _ => PackageSourceKind.WinGet,
        };
        if (string.IsNullOrWhiteSpace(app.PackageId)) return;
        _navigation.Navigate("details", new DetailsRequest(source, app.PackageId, app.Name, app.Version));
    }

    private void OnOperationCompleted(object? sender, OperationRecord record)
    {
        if (record.Kind != UpdateOperationKind.Uninstall) return;
        RunOnUiThread(() =>
        {
            var match = _all.FirstOrDefault(a => string.Equals(a.PackageId, record.PackageId, StringComparison.OrdinalIgnoreCase));
            if (match is null || record.Status != OperationStatus.Succeeded) return;
            _all = _all.Where(a => !ReferenceEquals(a, match) && !string.Equals(a.Id, match.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            ApplyFilter();
        });
    }
}
