using System.Text.Json.Serialization;

namespace OpenStore.Core.Models;

/// <summary>Identifies where a package comes from. Values are stable; the UI binds to them.</summary>
public enum PackageSourceKind
{
    WinGet = 0,
    MicrosoftStore = 1,
    Chocolatey = 2,
    GitHub = 3,
    Scoop = 4,
    Manual = 5,
}

public enum InstalledSourceKind
{
    Registry = 0,
    MicrosoftStore = 1,
    WinGet = 2,
    Chocolatey = 3,
    Scoop = 4,
    Manual = 5,
}

public enum PackageArchitecture
{
    Unknown = 0,
    X86 = 1,
    X64 = 2,
    Arm64 = 3,
    Neutral = 4,
    Arm = 5,
}

public enum InstallerFormat
{
    Unknown = 0,
    Exe = 1,
    Msi = 2,
    Msix = 3,
    Appx = 4,
    Zip = 5,
    Portable = 6,
    Script = 7,
}

public enum InstallState
{
    NotInstalled = 0,
    Installing = 1,
    Installed = 2,
    UpdateAvailable = 3,
    Uninstalling = 4,
    Failed = 5,
}

public enum DownloadState
{
    Queued = 0,
    Downloading = 1,
    Paused = 2,
    Verifying = 3,
    Completed = 4,
    Failed = 5,
    Cancelled = 6,
}
