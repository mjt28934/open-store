using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Data;
using OpenStore.Core.Models;
using OpenStore.Core.Services;
using OpenStore.Core.Updates;

namespace OpenStore.App.ViewModels;

/// <summary>Base class for page view models with async initialization and busy state.</summary>
public abstract partial class PageViewModel : ObservableObject
{
    private bool _initialized;

    [ObservableProperty]
    private bool _isBusy;

    partial void OnIsBusyChanged(bool value) => BusyChanged(value);

    /// <summary>Hook for pages whose derived state depends on the busy flag.</summary>
    protected virtual void BusyChanged(bool isBusy) { }

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    public virtual Task InitializeAsync() => Task.CompletedTask;

    /// <summary>
    /// Operation events are raised on the worker thread that finished the job. Collection and
    /// property updates must hop back to the UI thread or WinUI throws RPC_E_WRONG_THREAD.
    /// </summary>
    protected static void RunOnUiThread(Action action)
    {
        var queue = App.Windows?.Window?.DispatcherQueue;
        if (queue is null || queue.HasThreadAccess)
        {
            action();
            return;
        }
        queue.TryEnqueue(() => action());
    }

    public Task EnsureInitializedAsync(bool force = false)
    {
        if (_initialized && !force) return Task.CompletedTask;
        _initialized = true;
        return InitializeAsync();
    }

    /// <summary>Runs work with the busy state set and exceptions turned into a status message.</summary>
    protected async Task RunAsync(Func<Task> work, string? busyMessage = null)
    {
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            StatusMessage = busyMessage;
            await work().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Cancelled.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusMessage = null;
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>Shell-wide state: navigation, theme, notifications and global search.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly NavigationService _navigation;
    private readonly SettingsService _settings;
    private readonly NotificationService _notifications;
    private readonly UpdateScanner _updateScanner;
    private readonly ILogger<ShellViewModel> _logger;

    [ObservableProperty]
    private string _selectedTag = "home";

    [ObservableProperty]
    private bool _isPaneOpen = true;

    [ObservableProperty]
    private int _notificationCount;

    [ObservableProperty]
    private int _updateCount;

    [ObservableProperty]
    private bool _isCompact;

    [ObservableProperty]
    private string _pageTitle = "Home";

    public ShellViewModel(
        NavigationService navigation,
        SettingsService settings,
        NotificationService notifications,
        UpdateScanner updateScanner,
        ILogger<ShellViewModel> logger)
    {
        _navigation = navigation;
        _settings = settings;
        _notifications = notifications;
        _updateScanner = updateScanner;
        _logger = logger;

        _navigation.Navigated += (_, e) => SelectedTag = e.Route;
        _notifications.NotificationsChanged += async (_, _) => await RefreshCountsAsync().ConfigureAwait(false);
    }

    public SettingsService Settings => _settings;

    [RelayCommand]
    private void TogglePane() => IsPaneOpen = !IsPaneOpen;

    [RelayCommand]
    private void Navigate(string tag) => NavigateTo(tag);

    public void NavigateTo(string route, object? parameter = null)
    {
        SelectedTag = route;
        PageTitle = TitleFor(route);
        _navigation.Navigate(route, parameter);
    }

    public static string TitleFor(string tag) => tag switch
    {
        "home" => "Home",
        "discover" => "Discover",
        "applications" => "All applications",
        "updates" => "Updates",
        "installed" => "Installed",
        "downloads" => "Downloads",
        "categories" => "Categories",
        "sources" => "Sources",
        "settings" => "Settings",
        "details" => "Application",
        _ => "Open Store",
    };

    public async Task RefreshCountsAsync()
    {
        try
        {
            NotificationCount = await _notifications.GetUnreadCountAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read notification count");
        }
    }

    /// <summary>Runs the background update check according to the user's schedule.</summary>
    public async Task CheckForUpdatesAsync(bool silent)
    {
        try
        {
            var updates = await _updateScanner.ScanAsync(null).ConfigureAwait(true);
            UpdateCount = updates.Count;
            if (updates.Count > 0 && !silent)
            {
                NavigateTo("updates");
            }
            else if (updates.Count > 0 && silent && _settings.Current.NotifyWhenUpdatesAvailable)
            {
                await _notifications.NotifyAsync(
                    updates.Count == 1 ? "1 update available" : $"{updates.Count} updates available",
                    updates[0].App.Name + (updates.Count > 1 ? $" and {updates.Count - 1} more" : string.Empty),
                    NotificationKind.UpdateAvailable).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update check failed");
        }
    }

    public async Task InitializeAsync()
    {
        PageTitle = TitleFor(SelectedTag);
        await RefreshCountsAsync().ConfigureAwait(true);
    }
}
