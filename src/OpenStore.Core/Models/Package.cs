using System.Text.Json.Serialization;

namespace OpenStore.Core.Models;

/// <summary>
/// The normalized package shape every source produces. The UI never talks to a
/// package manager directly - it only sees <see cref="Package"/> instances.
/// </summary>
public sealed class Package
{
    /// <summary>Stable internal id: "{source}:{packageId}" lowercased.</summary>
    public string Id { get; set; } = string.Empty;

    public PackageSourceKind Source { get; set; }

    /// <summary>Source-native identifier (WinGet id, Store product id, choco id, repo full name).</summary>
    public string PackageId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ShortDescription { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string? LatestVersion { get; set; }
    public string? InstalledVersion { get; set; }

    public string? IconUrl { get; set; }

    /// <summary>Local file path to a cached icon, when the icon has been resolved.</summary>
    public string? IconPath { get; set; }

    public string? HomepageUrl { get; set; }
    public string? LicenseUrl { get; set; }
    public string? License { get; set; }
    public string? RepositoryUrl { get; set; }
    public string? ReleaseNotesUrl { get; set; }
    public string? ReleaseNotes { get; set; }
    public string? DownloadUrl { get; set; }
    public string? Sha256 { get; set; }
    public long? DownloadSize { get; set; }

    /// <summary>Other sources that also carry this product, e.g. "Chocolatey 3.0.24".</summary>
    public List<string>? AlternateSources { get; set; }

    public PackageArchitecture Architecture { get; set; } = PackageArchitecture.Unknown;
    public InstallerFormat InstallerFormat { get; set; } = InstallerFormat.Unknown;

    public string Category { get; set; } = "Utilities";
    public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();

    /// <summary>Popularity hint normalized to 0..100 where the source exposes one.</summary>
    public double Popularity { get; set; }

    public double? Rating { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }

    public bool IsInstalled { get; set; }
    public InstallState InstallState { get; set; } = InstallState.NotInstalled;

    /// <summary>True when the publisher is the upstream vendor (not a community repackage).</summary>
    public bool IsOfficial { get; set; }

    /// <summary>WinGet msstore ids start with a 12 char store product id; the store "installer" is appx.</summary>
    public bool RequiresElevation { get; set; }

    public string SourceLabel => Source switch
    {
        PackageSourceKind.WinGet => "WinGet",
        PackageSourceKind.MicrosoftStore => "Microsoft Store",
        PackageSourceKind.Chocolatey => "Chocolatey",
        PackageSourceKind.GitHub => "GitHub",
        PackageSourceKind.Scoop => "Scoop",
        _ => "Manual",
    };

    public string VersionDisplay => string.IsNullOrWhiteSpace(Version) ? "Unknown" : Version;

    /// <summary>False when the source could not name a version, so the card can omit the label.</summary>
    public bool HasVersion => !string.IsNullOrWhiteSpace(Version);

    public string ArchitectureDisplay => Architecture switch
    {
        PackageArchitecture.X64 => "x64",
        PackageArchitecture.X86 => "x86",
        PackageArchitecture.Arm64 => "ARM64",
        PackageArchitecture.Arm => "ARM",
        PackageArchitecture.Neutral => "Any",
        _ => "Unknown",
    };

    public string InstallerFormatDisplay => InstallerFormat switch
    {
        InstallerFormat.Exe => "EXE",
        InstallerFormat.Msi => "MSI",
        InstallerFormat.Msix => "MSIX",
        InstallerFormat.Appx => "APPX",
        InstallerFormat.Zip => "ZIP",
        InstallerFormat.Portable => "Portable",
        InstallerFormat.Script => "Script",
        _ => "Package",
    };

    public Package Clone() => (Package)MemberwiseClone();
}
