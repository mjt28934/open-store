using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.ViewModels;

/// <summary>
/// Application details. Loads live metadata for the selected package, shows versions,
/// requirements and release notes, and runs the real install/uninstall pipeline.
/// </summary>
public sealed partial class DetailsViewModel : PageViewModel
{
    private readonly PackageCatalog _catalog;
    private readonly SettingsService _settings;
    private readonly IconService _icons;
    private readonly OperationService _operations;
    private readonly NavigationService _navigation;
    private readonly ILogger<DetailsViewModel> _logger;

    private DetailsRequest? _request;

    public DetailsViewModel(
        PackageCatalog catalog,
        SettingsService settings,
        IconService icons,
        OperationService operations,
        NavigationService navigation,
        ILogger<DetailsViewModel> logger)
    {
        _catalog = catalog;
        _settings = settings;
        _icons = icons;
        _operations = operations;
        _navigation = navigation;
        _logger = logger;
        _operations.OperationUpdated += OnOperationUpdated;
    }

    public ObservableCollection<string> Versions { get; } = new();

    [ObservableProperty]
    private Package? _package;

    [ObservableProperty]
    private string _title = "Application";

    [ObservableProperty]
    private string _publisher = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private string _category = string.Empty;

    [ObservableProperty]
    private string _architectureText = string.Empty;

    [ObservableProperty]
    private string _formatText = string.Empty;

    [ObservableProperty]
    private string _sourceText = string.Empty;

    [ObservableProperty]
    private string? _releaseNotes;

    [ObservableProperty]
    private string? _homepageUrl;

    [ObservableProperty]
    private string? _repositoryUrl;

    [ObservableProperty]
    private string _licenseText = "Not specified";

    [ObservableProperty]
    private string _sizeText = "Unknown";

    [ObservableProperty]
    private string _installButtonText = "Install";

    [ObservableProperty]
    private string _actionStatus = string.Empty;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isInstalling;

    [ObservableProperty]
    private bool _isInstalled;

    [ObservableProperty]
    private bool _hasReleaseNotes;

    [ObservableProperty]
    private bool _hasLinks;

    [ObservableProperty]
    private bool _isReady;

    [ObservableProperty]
    private string _securitySummary = "Downloads use HTTPS and are verified before they run.";

    [ObservableProperty]
    private string _packageIdText = string.Empty;

    public bool CanInstall => Package is not null && !IsInstalled && !IsInstalling;

    /// <summary>True when the source actually published more than one version.</summary>
    public bool HasVersions => Versions.Count > 0;

    private void RefreshVersionState() => OnPropertyChanged(nameof(HasVersions));

    /// <summary>Called by the shell before the page is created.</summary>
    public void Load(DetailsRequest request)
    {
        _request = request;
        Title = request.Name ?? request.PackageId;
        Versions.Clear();
        RefreshVersionState();
        _ = EnsureInitializedAsync(force: true);
    }

    public override async Task InitializeAsync()
    {
        if (_request is null) return;

        IsBusy = true;
        ErrorMessage = null;
        IsReady = false;
        try
        {
            await LoadAsync(_request);
            IsReady = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load details for {Id}", _request.PackageId);
            ErrorMessage = "This package could not be loaded from its source. It may have been removed, or the source is unreachable.";
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanInstall));
        }
    }

    private async Task LoadAsync(DetailsRequest request)
    {
        Package package;
        try
        {
            package = await _catalog.GetDetailsAsync(request.Source, request.PackageId) ?? Placeholder(request);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Details fetch failed for {Id}", request.PackageId);
            package = Placeholder(request);
            ErrorMessage = "Live metadata is unavailable. Actions still run through the package manager where possible.";
        }

        Package = package;
        Title = string.IsNullOrWhiteSpace(package.Name) ? request.PackageId : package.Name;
        PackageIdText = package.PackageId;
        Publisher = string.IsNullOrWhiteSpace(package.Publisher) ? "Publisher unknown" : package.Publisher;
        Description = string.IsNullOrWhiteSpace(package.Description) ? package.ShortDescription : package.Description;
        if (string.IsNullOrWhiteSpace(Description)) Description = "No description was published for this package.";
        VersionText = package.VersionDisplay;
        Category = package.Category;
        ArchitectureText = package.ArchitectureDisplay;
        FormatText = package.InstallerFormatDisplay;
        SourceText = package.SourceLabel;
        ReleaseNotes = package.ReleaseNotes;
        HasReleaseNotes = !string.IsNullOrWhiteSpace(package.ReleaseNotes);
        HomepageUrl = package.HomepageUrl;
        RepositoryUrl = package.RepositoryUrl;
        HasLinks = !string.IsNullOrWhiteSpace(package.HomepageUrl) || !string.IsNullOrWhiteSpace(package.RepositoryUrl);
        LicenseText = string.IsNullOrWhiteSpace(package.License) ? "Not specified" : package.License;
        SizeText = package.DownloadSize is > 0 ? InstalledApp.FormatBytes(package.DownloadSize.Value) : "Unknown";

        IsInstalled = package.IsInstalled;
        InstallButtonText = IsInstalled ? "Installed" : "Install";
        SecuritySummary = package.Source switch
        {
            PackageSourceKind.WinGet => "Installed through Windows Package Manager, which checks the installer hash published in the community manifest.",
            PackageSourceKind.MicrosoftStore => "Installed through the Microsoft Store service. Packages are signed by their publisher.",
            PackageSourceKind.Chocolatey => "Installed through Chocolatey with the checksum published in the package metadata. The Chocolatey client must be present.",
            PackageSourceKind.Scoop => "Installed through Scoop using the bucket manifest and its SHA-256 hash. Scoop must be present.",
            PackageSourceKind.GitHub => "Downloaded over HTTPS to the managed cache, checked against the release digest when GitHub publishes one, then signature-checked before it is launched.",
            _ => SecuritySummary,
        };
        OnPropertyChanged(nameof(CanInstall));

        var icon = await _icons.EnsureIconAsync(package);
        if (icon is not null)
        {
            package.IconPath = icon;
            OnPropertyChanged(nameof(Package));
        }

        await LoadVersionsAsync(package);
    }

    private async Task LoadVersionsAsync(Package package)
    {
        Versions.Clear();
        RefreshVersionState();
        if (package.Source is not (PackageSourceKind.WinGet or PackageSourceKind.GitHub or PackageSourceKind.Chocolatey)) return;

        try
        {
            var source = _catalog.GetSource(package.Source);
            if (source is null) return;
            var versions = await source.GetVersionsAsync(package.PackageId);
            foreach (var version in versions.Take(20)) Versions.Add(version);
            RefreshVersionState();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Version list failed for {Id}", package.PackageId);
        }
    }

    private static Package Placeholder(DetailsRequest request) => new()
    {
        Id = $"{request.Source}:{request.PackageId}".ToLowerInvariant(),
        Source = request.Source,
        PackageId = request.PackageId,
        Name = request.Name ?? request.PackageId,
        Version = request.Version ?? string.Empty,
        Category = "Utilities",
        ShortDescription = "Details could not be loaded right now.",
    };

    [RelayCommand]
    private async Task InstallAsync()
    {
        if (Package is null) return;

        var package = Package;
        var isUpdate = package.InstallState == InstallState.UpdateAvailable ||
                       (!string.IsNullOrWhiteSpace(package.LatestVersion) &&
                        !string.IsNullOrWhiteSpace(package.InstalledVersion) &&
                        package.LatestVersion != package.InstalledVersion);

        IsInstalling = true;
        Progress = 0;
        ActionStatus = "Starting";
        OnPropertyChanged(nameof(CanInstall));
        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                Progress = Math.Clamp(p.Percent, 0, 100);
                ActionStatus = string.IsNullOrWhiteSpace(p.Detail) ? p.Stage : $"{p.Stage} — {p.Detail}";
            });

            var result = await _operations.InstallAsync(package, _settings.Current.PreferSilentInstall, isUpdate, progress);
            if (result.Success)
            {
                IsInstalled = true;
                InstallButtonText = "Installed";
                ActionStatus = result.Message ?? "Completed";
                package.IsInstalled = true;
                package.InstallState = InstallState.Installed;
                package.InstalledVersion = result.InstalledVersion ?? package.Version;
                ErrorMessage = null;
            }
            else
            {
                ActionStatus = result.UserCancelled ? "Cancelled" : result.Message ?? "Failed";
                if (!result.UserCancelled) ErrorMessage = result.Message;
            }
        }
        finally
        {
            IsInstalling = false;
            OnPropertyChanged(nameof(CanInstall));
        }
    }

    [RelayCommand]
    private async Task UninstallAsync()
    {
        if (Package is null) return;
        var app = new InstalledApp
        {
            Id = $"{Package.SourceLabel}:{Package.PackageId}".ToLowerInvariant(),
            Name = Package.Name,
            Publisher = Package.Publisher,
            Version = Package.InstalledVersion ?? Package.Version,
            PackageId = Package.PackageId,
            Source = Package.Source switch
            {
                PackageSourceKind.MicrosoftStore => InstalledSourceKind.MicrosoftStore,
                PackageSourceKind.Chocolatey => InstalledSourceKind.Chocolatey,
                PackageSourceKind.Scoop => InstalledSourceKind.Scoop,
                _ => InstalledSourceKind.WinGet,
            },
        };

        IsInstalling = true;
        ActionStatus = "Uninstalling";
        OnPropertyChanged(nameof(CanInstall));
        try
        {
            var result = await _operations.UninstallAsync(app);
            ActionStatus = result.Success ? "Uninstalled" : result.Message ?? "Uninstall failed";
            if (result.Success)
            {
                IsInstalled = false;
                InstallButtonText = "Install";
            }
        }
        finally
        {
            IsInstalling = false;
            OnPropertyChanged(nameof(CanInstall));
        }
    }

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open {Url}", url);
        }
    }

    [RelayCommand]
    private void CopyId()
    {
        if (Package is null) return;
        try
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(Package.PackageId);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            ActionStatus = "Package id copied";
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Clipboard unavailable");
        }
    }

    [RelayCommand]
    private void GoBack() => _navigation.Navigate("discover");

    private void OnOperationUpdated(object? sender, OperationRecord record)
    {
        if (Package is null) return;
        if (!string.Equals(record.PackageId, Package.PackageId, StringComparison.OrdinalIgnoreCase)) return;
        RunOnUiThread(() =>
        {
            Progress = record.Progress;
            ActionStatus = record.StatusText;
        });
    }
}
