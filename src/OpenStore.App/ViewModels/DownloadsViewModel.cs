using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenStore.App.Services;
using OpenStore.Core.Install;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.ViewModels;

/// <summary>
/// Downloads. A direct-download queue for installers that are not handed to a package
/// manager, plus the live operation queue so installs and updates can be cancelled.
/// </summary>
public sealed partial class DownloadsViewModel : PageViewModel
{
    private readonly OperationService _operations;
    private readonly SettingsService _settings;
    private readonly DownloadManager _downloads;
    private readonly ILogger<DownloadsViewModel> _logger;

    public DownloadsViewModel(
        OperationService operations,
        SettingsService settings,
        DownloadManager downloads,
        ILogger<DownloadsViewModel> logger)
    {
        _operations = operations;
        _settings = settings;
        _downloads = downloads;
        _logger = logger;

        _operations.OperationUpdated += OnOperationUpdated;
        foreach (var record in _operations.Operations) Operations.Add(new OperationItem(record));
    }

    public ObservableCollection<OperationItem> Operations { get; } = new();

    [ObservableProperty]
    private string _downloadDirectory = string.Empty;

    [ObservableProperty]
    private string _summary = "No active transfers";

    [ObservableProperty]
    private bool _hasOperations;

    [ObservableProperty]
    private string _urlText = string.Empty;

    [ObservableProperty]
    private string _fileNameText = string.Empty;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private double _downloadProgress;

    [ObservableProperty]
    private string _downloadStatus = string.Empty;

    public override Task InitializeAsync()
    {
        DownloadDirectory = _settings.Current.AbsoluteDownloadDirectory;
        RebuildFromService();
        return Task.CompletedTask;
    }

    private void RebuildFromService()
    {
        Operations.Clear();
        foreach (var record in _operations.Operations) Operations.Add(new OperationItem(record));
        RefreshSummary();
    }

    private void RefreshSummary()
    {
        HasOperations = Operations.Count > 0;
        var active = Operations.Count(o => o.Record.Status is OperationStatus.Downloading or OperationStatus.Installing or OperationStatus.Verifying or OperationStatus.Pending);
        Summary = active > 0
            ? $"{active} transfer{(active == 1 ? "" : "s")} in progress"
            : Operations.Count > 0 ? "No active transfers" : "No downloads yet";
    }

    private void OnOperationUpdated(object? sender, OperationRecord record)
    {
        RunOnUiThread(() =>
        {
            var item = Operations.FirstOrDefault(o => o.Record.Id == record.Id);
            if (item is null)
            {
                Operations.Insert(0, new OperationItem(record));
            }
            else
            {
                item.Refresh();
            }
            RefreshSummary();
        });
    }

    [RelayCommand]
    private void Cancel(OperationItem? item)
    {
        if (item is null) return;
        if (_operations.Cancel(item.Record.Id))
        {
            item.Record.StatusText = "Cancelling";
            item.Refresh();
        }
        else
        {
            StatusMessage = "That operation already finished.";
        }
    }

    [RelayCommand]
    private void Retry(OperationItem? item)
    {
        if (item is null) return;
        StatusMessage = "Use the package's page or the Updates list to retry; retrying replays the exact source request.";
    }

    [RelayCommand]
    private void ClearFinished()
    {
        _operations.ClearFinishedOperations();
        RebuildFromService();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            var directory = _settings.Current.AbsoluteDownloadDirectory;
            System.IO.Directory.CreateDirectory(directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { directory }, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open download folder");
            StatusMessage = "The download folder could not be opened.";
        }
    }

    [RelayCommand]
    private async Task DownloadDirectAsync()
    {
        var url = UrlText.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            StatusMessage = "Enter a valid HTTPS URL. HTTP downloads are refused.";
            return;
        }

        var fileName = string.IsNullOrWhiteSpace(FileNameText) ? Path.GetFileName(uri.LocalPath) : FileNameText.Trim();
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "download.bin";

        IsDownloading = true;
        DownloadProgress = 0;
        DownloadStatus = "Starting";
        try
        {
            var progress = new Progress<DownloadManager.DownloadProgress>(p =>
            {
                DownloadProgress = p.TotalBytes is > 0 ? p.BytesReceived * 100.0 / p.TotalBytes.Value : 0;
                var speed = p.BytesPerSecond > 0 ? $" · {InstalledApp.FormatBytes((long)p.BytesPerSecond)}/s" : string.Empty;
                DownloadStatus = $"{InstalledApp.FormatBytes(p.BytesReceived)}" +
                                 (p.TotalBytes is > 0 ? $" of {InstalledApp.FormatBytes(p.TotalBytes.Value)}" : string.Empty) + speed;
            });

            var path = await _downloads.DownloadAsync(
                new DownloadManager.DownloadRequest(url, fileName, null, null), progress);

            DownloadStatus = $"Saved to {path}";
            DownloadProgress = 100;
            FileNameText = string.Empty;
            UrlText = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Direct download failed");
            DownloadStatus = ex.Message;
        }
        finally
        {
            IsDownloading = false;
        }
    }
}

/// <summary>Live view of an operation record for the downloads list.</summary>
public sealed partial class OperationItem : ObservableObject
{
    public OperationItem(OperationRecord record)
    {
        Record = record;
    }

    public OperationRecord Record { get; }

    public string Name => Record.PackageName;
    public string Kind => Record.Kind switch
    {
        UpdateOperationKind.Install => "Install",
        UpdateOperationKind.Update => "Update",
        _ => "Uninstall",
    };

    public string Status => Record.StatusText;
    public double Progress => Record.Progress;
    public string ProgressText => Record.IsTerminal
        ? Record.CompletedAt is { } completed ? completed.ToString("t") : string.Empty
        : $"{Record.Progress:0}%";

    public bool IsActive => !Record.IsTerminal;
    public bool CanCancel => Record.Status is OperationStatus.Installing or OperationStatus.Downloading or OperationStatus.Verifying or OperationStatus.Pending;
    public bool HasError => Record.Status == OperationStatus.Failed;
    public string? Error => Record.ErrorMessage;
    public string Source => Record.Source switch
    {
        PackageSourceKind.MicrosoftStore => "Microsoft Store",
        PackageSourceKind.GitHub => "GitHub",
        PackageSourceKind.Chocolatey => "Chocolatey",
        PackageSourceKind.Scoop => "Scoop",
        PackageSourceKind.WinGet => "WinGet",
        _ => "Manual",
    };

    public void Refresh()
    {
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(Error));
    }
}
