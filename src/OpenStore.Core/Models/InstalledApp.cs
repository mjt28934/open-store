namespace OpenStore.Core.Models;

/// <summary>An application detected as installed on this machine.</summary>
public sealed class InstalledApp
{
    /// <summary>Stable identity key, e.g. "winget:Git.Git" or "registry:{productcode}".</summary>
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string? LatestVersion { get; set; }

    public InstalledSourceKind Source { get; set; }

    /// <summary>Source-native package id when known (WinGet id, choco id, store product id).</summary>
    public string? PackageId { get; set; }

    public string? InstallLocation { get; set; }
    public string? DisplayIcon { get; set; }
    public string? UninstallString { get; set; }
    public string? ProductCode { get; set; }
    public string? RegistryKey { get; set; }
    public string? ExecutePath { get; set; }
    public string? IconPath { get; set; }

    public DateTimeOffset? InstalledAt { get; set; }
    public long? EstimatedSize { get; set; }

    public bool UpdateAvailable { get; set; }
    public bool IsIgnored { get; set; }
    public bool IsPinned { get; set; }
    public bool RequiresElevation { get; set; }

    public string SourceLabel => Source switch
    {
        InstalledSourceKind.WinGet => "WinGet",
        InstalledSourceKind.MicrosoftStore => "Microsoft Store",
        InstalledSourceKind.Chocolatey => "Chocolatey",
        InstalledSourceKind.Scoop => "Scoop",
        InstalledSourceKind.Registry => "Registry",
        _ => "Manual",
    };

    public string VersionDisplay => string.IsNullOrWhiteSpace(Version) ? "Unknown" : Version;

    /// <summary>Two-letter monogram shown when an executable icon cannot be decoded.</summary>
    public string Initials
    {
        get
        {
            var words = Name.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return "?";
            if (words.Length == 1) return words[0].Length >= 2 ? words[0][..2].ToUpperInvariant() : words[0].ToUpperInvariant();
            return $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
        }
    }

    public string StatusDisplay => UpdateAvailable
        ? LatestVersion is { Length: > 0 } latest ? $"Update to {latest}" : "Update available"
        : "Up to date";

    public string SizeDisplay => EstimatedSize is > 0
        ? FormatBytes(EstimatedSize.Value)
        : "Unknown";

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.#} {units[unit]}";
    }
}
