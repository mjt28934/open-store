using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using OpenStore.App.Services;
using OpenStore.Core.Data;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.ViewModels;

/// <summary>
/// Settings. Every switch writes through to settings.json and, where Windows requires it,
/// to the registry (start with Windows) or to services that act on the value immediately
/// (theme, silent install, verification).
/// </summary>
public sealed partial class SettingsViewModel : PageViewModel
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "OpenStore";

    private readonly SettingsService _settings;
    private readonly IconService _icons;
    private readonly CatalogRepository _repository;
    private readonly OperationService _operations;
    private readonly ILogger<SettingsViewModel> _logger;

    private bool _loading;

    public SettingsViewModel(
        SettingsService settings,
        IconService icons,
        CatalogRepository repository,
        OperationService operations,
        ILogger<SettingsViewModel> logger)
    {
        _settings = settings;
        _icons = icons;
        _repository = repository;
        _operations = operations;
        _logger = logger;

        Themes = new ObservableCollection<string> { "System", "Light", "Dark" };
        Frequencies = new ObservableCollection<string> { "Manual", "Hourly", "Every 6 hours", "Daily", "Weekly" };
    }

    public ObservableCollection<string> Themes { get; }
    public ObservableCollection<string> Frequencies { get; }

    private AppSettings S => _settings.Current;

    // --- general ---------------------------------------------------------

    [ObservableProperty]
    private string _selectedTheme = "System";

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private string _downloadDirectory = string.Empty;

    [ObservableProperty]
    private bool _autoCheckForUpdates;

    [ObservableProperty]
    private string _selectedFrequency = "Daily";

    [ObservableProperty]
    private bool _preferSilentInstall;

    [ObservableProperty]
    private bool _requestElevation;

    [ObservableProperty]
    private bool _verifyChecksums;

    [ObservableProperty]
    private bool _verifySignatures;

    [ObservableProperty]
    private bool _keepInstallerCache;

    [ObservableProperty]
    private bool _notifyInstallCompleted;

    [ObservableProperty]
    private bool _notifyInstallFailed;

    [ObservableProperty]
    private bool _notifyUpdates;

    [ObservableProperty]
    private bool _notifyDownloadCompleted;

    [ObservableProperty]
    private bool _notifyDownloadFailed;

    [ObservableProperty]
    private string _catalogCountText = "Checking...";

    [ObservableProperty]
    private string _storageText = "Checking...";

    [ObservableProperty]
    private string _logDirectory = string.Empty;

    [ObservableProperty]
    private string _settingsFile = string.Empty;

    [ObservableProperty]
    private string _versionText = "1.0.0";

    [ObservableProperty]
    private string _statusText = string.Empty;

    public override async Task InitializeAsync()
    {
        _loading = true;
        try
        {
            SelectedTheme = S.Theme switch
            {
                AppTheme.Light => "Light",
                AppTheme.Dark => "Dark",
                _ => "System",
            };
            DownloadDirectory = S.AbsoluteDownloadDirectory;
            AutoCheckForUpdates = S.AutoCheckForUpdates;
            SelectedFrequency = S.UpdateFrequency switch
            {
                UpdateFrequency.Manual => "Manual",
                UpdateFrequency.Hourly => "Hourly",
                UpdateFrequency.EverySixHours => "Every 6 hours",
                UpdateFrequency.Weekly => "Weekly",
                _ => "Daily",
            };
            PreferSilentInstall = S.PreferSilentInstall;
            RequestElevation = S.RequestElevationWhenNeeded;
            VerifyChecksums = S.VerifyChecksums;
            VerifySignatures = S.VerifySignatures;
            KeepInstallerCache = S.KeepInstallerCache;
            NotifyInstallCompleted = S.NotifyInstallCompleted;
            NotifyInstallFailed = S.NotifyInstallFailed;
            NotifyUpdates = S.NotifyWhenUpdatesAvailable;
            NotifyDownloadCompleted = S.NotifyDownloadCompleted;
            NotifyDownloadFailed = S.NotifyDownloadFailed;
            StartWithWindows = IsRegisteredForStartup();
            LogDirectory = ProcessRunner.LogDirectory;
            SettingsFile = _settings.SettingsPath;
            VersionText = typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        }
        finally
        {
            _loading = false;
        }

        _ = LoadDiagnosticsAsync();
    }

    private async Task LoadDiagnosticsAsync()
    {
        try
        {
            var count = await _repository.GetCatalogCountAsync();
            CatalogCountText = count == 0
                ? "No cached packages yet"
                : $"{count:N0} cached package{(count == 1 ? "" : "s")}";

            var storage = await Task.Run(() =>
            {
                long Size(string path) => Directory.Exists(path)
                    ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                        .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } })
                    : 0L;

                return Size(IconService.IconDirectory)
                     + Size(Path.Combine(AppSettings.AppDataDirectory, "logs"))
                     + (File.Exists(_repository.DatabasePath) ? new FileInfo(_repository.DatabasePath).Length : 0);
            });
            StorageText = InstalledApp.FormatBytes(storage);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Diagnostics load failed");
            CatalogCountText = "Unavailable";
            StorageText = "Unavailable";
        }
    }

    // --- change handlers -------------------------------------------------

    partial void OnSelectedThemeChanged(string value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.Theme = value switch
        {
            "Light" => AppTheme.Light,
            "Dark" => AppTheme.Dark,
            _ => AppTheme.System,
        }, () => App.Services.GetRequiredService<AppWindowService>().ApplyTheme(S.Theme));
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_loading) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;
            if (value)
            {
                var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "OpenStore.exe");
                key.SetValue(RunValueName, $"\"{exe}\" --minimized");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
            _ = ApplyAsync(() => S.StartWithWindows = value, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update startup registration");
            StatusText = "Windows blocked the startup registration. Add it manually in Settings > Apps > Startup.";
        }
    }

    partial void OnAutoCheckForUpdatesChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.AutoCheckForUpdates = value);
    }

    partial void OnSelectedFrequencyChanged(string value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.UpdateFrequency = value switch
        {
            "Manual" => UpdateFrequency.Manual,
            "Hourly" => UpdateFrequency.Hourly,
            "Every 6 hours" => UpdateFrequency.EverySixHours,
            "Weekly" => UpdateFrequency.Weekly,
            _ => UpdateFrequency.Daily,
        });
    }

    partial void OnPreferSilentInstallChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.PreferSilentInstall = value);
    }

    partial void OnRequestElevationChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.RequestElevationWhenNeeded = value);
    }

    partial void OnVerifyChecksumsChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.VerifyChecksums = value);
    }

    partial void OnVerifySignaturesChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.VerifySignatures = value);
    }

    partial void OnKeepInstallerCacheChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.KeepInstallerCache = value);
    }

    partial void OnNotifyInstallCompletedChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.NotifyInstallCompleted = value);
    }

    partial void OnNotifyInstallFailedChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.NotifyInstallFailed = value);
    }

    partial void OnNotifyUpdatesChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.NotifyWhenUpdatesAvailable = value);
    }

    partial void OnNotifyDownloadCompletedChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.NotifyDownloadCompleted = value);
    }

    partial void OnNotifyDownloadFailedChanged(bool value)
    {
        if (_loading) return;
        _ = ApplyAsync(() => S.NotifyDownloadFailed = value);
    }

    private async Task ApplyAsync(Action mutate, Action? afterSave = null)
    {
        try
        {
            mutate();
            await _settings.PersistAsync();
            afterSave?.Invoke();
            StatusText = "Saved";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save settings");
            StatusText = "Settings could not be saved: " + ex.Message;
        }
    }

    private static bool IsRegisteredForStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValueName) is string;
        }
        catch
        {
            return false;
        }
    }

    // --- commands --------------------------------------------------------

    [RelayCommand]
    private async Task ChooseDownloadFolderAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Services.GetRequiredService<AppWindowService>().Window);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;

            DownloadDirectory = folder.Path;
            await ApplyAsync(() => S.DownloadDirectory = folder.Path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Folder picker failed");
            StatusText = "The folder picker could not open. You can type a path instead.";
        }
    }

    [RelayCommand]
    private async Task ResetDownloadFolderAsync()
    {
        DownloadDirectory = AppSettings.DefaultDownloadDirectory;
        await ApplyAsync(() => S.DownloadDirectory = AppSettings.DefaultDownloadDirectory);
    }

    [RelayCommand]
    private async Task ClearIconCacheAsync()
    {
        await _icons.ClearCacheAsync();
        await LoadDiagnosticsAsync();
        StatusText = "Icon cache cleared. Icons reload as you browse.";
    }

    [RelayCommand]
    private async Task ClearCatalogCacheAsync()
    {
        await _repository.ClearCatalogAsync();
        await LoadDiagnosticsAsync();
        StatusText = "Cached catalog metadata cleared.";
    }

    [RelayCommand]
    private void OpenDownloadFolder() => OpenPath(S.AbsoluteDownloadDirectory);

    [RelayCommand]
    private void OpenLogFolder() => OpenPath(ProcessRunner.LogDirectory);

    [RelayCommand]
    private void OpenDataFolder() => OpenPath(AppSettings.AppDataDirectory);

    [RelayCommand]
    private void OpenSettingsFile() => OpenPath(Path.GetDirectoryName(_settings.SettingsPath) ?? AppSettings.AppDataDirectory);

    private void OpenPath(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open {Path}", path);
            StatusText = "That folder could not be opened.";
        }
    }
}
