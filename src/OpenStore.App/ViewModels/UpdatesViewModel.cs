using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Models;
using OpenStore.Core.Services;
using OpenStore.Core.Updates;

namespace OpenStore.App.ViewModels;

/// <summary>
/// Available updates. Scans with WinGet plus the other package managers, then updates one
/// app, many apps, or ignores the selected update. Progress comes from the real pipeline.
/// </summary>
public sealed partial class UpdatesViewModel : PageViewModel
{
    private readonly UpdateScanner _scanner;
    private readonly OperationService _operations;
    private readonly SettingsService _settings;
    private readonly NavigationService _navigation;
    private readonly ILogger<UpdatesViewModel> _logger;

    public UpdatesViewModel(
        UpdateScanner scanner,
        OperationService operations,
        SettingsService settings,
        NavigationService navigation,
        ILogger<UpdatesViewModel> logger)
    {
        _scanner = scanner;
        _operations = operations;
        _settings = settings;
        _navigation = navigation;
        _logger = logger;
        _operations.OperationCompleted += OnOperationCompleted;
    }

    public ObservableCollection<AppUpdate> Updates { get; } = new();

    [ObservableProperty]
    private string _summary = "Updates have not been checked yet";

    [ObservableProperty]
    private bool _hasUpdates;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private bool _isUpdating;

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string? _lastCheckedText;

    [ObservableProperty]
    private int _selectedCount;

    [ObservableProperty]
    private bool _includeMajorUpdates = true;

    public string UpdateAllLabel => Updates.Count switch
    {
        0 => "Update all",
        1 => "Update 1 app",
        _ => $"Update all ({Updates.Count})",
    };

    public override Task InitializeAsync() => ScanAsync();

    [RelayCommand]
    private async Task ScanAsync()
    {
        await RunAsync(async () =>
        {
            var progress = new Progress<string>(message => ProgressText = message);
            var found = await _scanner.ScanAsync(progress);

            Updates.Clear();
            foreach (var update in found) Updates.Add(update);

            HasUpdates = Updates.Count > 0;
            IsEmpty = Updates.Count == 0;
            LastCheckedText = $"Checked {DateTime.Now:t}";
            Summary = Updates.Count == 0
                ? "Everything is up to date"
                : Updates.Count == 1
                    ? "1 update available"
                    : $"{Updates.Count} updates available";
            OnPropertyChanged(nameof(UpdateAllLabel));
            ProgressText = string.Empty;
        }, "Checking for updates...");
    }

    [RelayCommand]
    private async Task UpdateAsync(AppUpdate? update)
    {
        if (update is null || IsUpdating) return;
        IsUpdating = true;
        ProgressPercent = 0;
        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                ProgressPercent = Math.Clamp(p.Percent, 0, 100);
                ProgressText = string.IsNullOrWhiteSpace(p.Detail) ? p.Stage : $"{p.Stage} — {p.Detail}";
            });

            var result = await _operations.ApplyUpdateAsync(update, _settings.Current.PreferSilentInstall, progress);
            ProgressText = result.Success ? $"Updated {update.Name}" : result.UserCancelled ? "Cancelled" : result.Message ?? "Update failed";
            if (!result.Success)
            {
                StatusMessage = result.Message;
            }
            else
            {
                Updates.Remove(update);
                HasUpdates = Updates.Count > 0;
                IsEmpty = Updates.Count == 0;
                Summary = Updates.Count == 0 ? "Everything is up to date" : $"{Updates.Count} update{(Updates.Count == 1 ? "" : "s")} available";
                OnPropertyChanged(nameof(UpdateAllLabel));
            }
        }
        finally
        {
            IsUpdating = false;
        }
    }

    [RelayCommand]
    private async Task UpdateAllAsync()
    {
        if (Updates.Count == 0 || IsUpdating) return;
        IsUpdating = true;
        var total = Updates.Count;
        var done = 0;
        var failed = 0;
        try
        {
            foreach (var update in Updates.ToList())
            {
                if (!IncludeMajorUpdates && update.IsMajor) continue;

                ProgressText = $"Updating {update.Name} ({done + 1} of {total})";
                var progress = new Progress<InstallProgress>(p =>
                {
                    ProgressPercent = Math.Clamp(((done * 100) + p.Percent) / total, 0, 100);
                });

                var result = await _operations.ApplyUpdateAsync(update, _settings.Current.PreferSilentInstall, progress);
                if (result.Success || result.UserCancelled)
                {
                    Updates.Remove(update);
                }
                else
                {
                    failed++;
                }
                done++;
            }

            ProgressPercent = 100;
            HasUpdates = Updates.Count > 0;
            IsEmpty = Updates.Count == 0;
            Summary = Updates.Count == 0 ? "Everything is up to date" : $"{Updates.Count} update{(Updates.Count == 1 ? "" : "s")} remaining";
            ProgressText = failed == 0
                ? $"Updated {done} app{(done == 1 ? "" : "s")}"
                : $"Updated {done - failed} of {done}. {failed} failed — see Activity for details.";
            OnPropertyChanged(nameof(UpdateAllLabel));
        }
        finally
        {
            IsUpdating = false;
        }
    }

    [RelayCommand]
    private async Task IgnoreAsync(AppUpdate? update)
    {
        if (update is null) return;
        var key = UpdateScanner.IgnoreKey(update);
        await _settings.UpdateAsync(s =>
        {
            if (!s.IgnoredUpdates.Contains(key, StringComparer.OrdinalIgnoreCase)) s.IgnoredUpdates.Add(key);
        });

        Updates.Remove(update);
        HasUpdates = Updates.Count > 0;
        IsEmpty = Updates.Count == 0;
        Summary = Updates.Count == 0 ? "Everything is up to date" : $"{Updates.Count} update{(Updates.Count == 1 ? "" : "s")} available";
        OnPropertyChanged(nameof(UpdateAllLabel));
    }

    [RelayCommand]
    private void OpenDetails(AppUpdate? update)
    {
        if (update is null) return;
        _navigation.Navigate("details", new DetailsRequest(update.Source, update.App.PackageId ?? update.App.Id, update.Name, update.LatestVersion));
    }

    [RelayCommand]
    private async Task ClearIgnoredAsync()
    {
        await _settings.UpdateAsync(s => s.IgnoredUpdates.Clear());
        await ScanAsync();
    }

    private void OnOperationCompleted(object? sender, OperationRecord record)
    {
        if (record.Kind != UpdateOperationKind.Update) return;
        RunOnUiThread(() =>
        {
            var match = Updates.FirstOrDefault(u =>
                string.Equals(u.App.PackageId, record.PackageId, StringComparison.OrdinalIgnoreCase));
            if (match is null) return;
            if (record.Status == OperationStatus.Succeeded)
            {
                Updates.Remove(match);
                HasUpdates = Updates.Count > 0;
                IsEmpty = Updates.Count == 0;
                OnPropertyChanged(nameof(UpdateAllLabel));
            }
        });
    }
}
