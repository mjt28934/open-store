namespace OpenStore.Core.Models;

public enum AppTheme
{
    System = 0,
    Light = 1,
    Dark = 2,
}

public enum UpdateFrequency
{
    Manual = 0,
    Hourly = 1,
    EverySixHours = 2,
    Daily = 3,
    Weekly = 4,
}

/// <summary>User configuration, persisted as JSON in %LocalAppData%\Open Store\settings.json.</summary>
public sealed class AppSettings
{
    // General
    public AppTheme Theme { get; set; } = AppTheme.System;
    public bool StartWithWindows { get; set; }

    // Reserved for a future tray integration; false until that exists so the UI never
    // promises behaviour the app does not have.
    public bool MinimizeToTray { get; set; }
    public bool CloseToTray { get; set; }
    public string Language { get; set; } = "en-US";
    public string DownloadDirectory { get; set; } = DefaultDownloadDirectory;
    public bool ShowWelcomeOnStartup { get; set; } = true;

    // Updates
    public bool AutoCheckForUpdates { get; set; } = true;
    public UpdateFrequency UpdateFrequency { get; set; } = UpdateFrequency.Daily;
    public bool NotifyWhenUpdatesAvailable { get; set; } = true;
    public List<string> IgnoredUpdates { get; set; } = new();

    // Installation
    public bool PreferSilentInstall { get; set; } = true;
    public bool RequestElevationWhenNeeded { get; set; } = true;
    public int MaxConcurrentInstalls { get; set; } = 1;
    public int MaxConcurrentDownloads { get; set; } = 3;
    public bool VerifyChecksums { get; set; } = true;
    public bool VerifySignatures { get; set; } = true;
    public bool KeepInstallerCache { get; set; } = true;

    // Sources
    public bool EnableWinGet { get; set; } = true;
    public bool EnableMicrosoftStore { get; set; } = true;
    public bool EnableChocolatey { get; set; } = true;
    public bool EnableGitHub { get; set; } = true;
    public bool EnableScoop { get; set; } = true;
    public List<string> CustomScoopBuckets { get; set; } = new();
    public string? GitHubClientId { get; set; }
    public bool UseGitHubToken { get; set; }

    // Notifications
    public bool NotifyInstallCompleted { get; set; } = true;
    public bool NotifyInstallFailed { get; set; } = true;
    public bool NotifyDownloadCompleted { get; set; } = true;
    public bool NotifyDownloadFailed { get; set; } = true;

    // Search
    public List<string> SearchHistory { get; set; } = new();

    public static string AppDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Open Store");

    public static string DefaultDownloadDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Open Store");

    public string AbsoluteDownloadDirectory =>
        Environment.ExpandEnvironmentVariables(string.IsNullOrWhiteSpace(DownloadDirectory)
            ? DefaultDownloadDirectory
            : DownloadDirectory);
}
