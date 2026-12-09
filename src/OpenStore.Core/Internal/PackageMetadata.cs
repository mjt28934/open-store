using System.Text.RegularExpressions;
using OpenStore.Core.Models;

namespace OpenStore.Core.Internal;

/// <summary>
/// Categorization and metadata helpers shared by all package sources. Category detection
/// is keyword based because no package manager exposes a normalized Windows software
/// taxonomy; this keeps discovery usable without inventing data.
/// </summary>
public static partial class PackageMetadata
{
    public static readonly IReadOnlyList<string> Categories =
    [
        "Browsers", "Development", "Gaming", "Multimedia", "Productivity", "Communication",
        "Security", "Utilities", "Customization", "System Tools", "Education", "AI Tools"
    ];

    private static readonly Dictionary<string, string[]> CategoryKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Browsers"] = ["browser", "chrome", "firefox", "brave", "edge", "opera", "vivaldi", "webkit", "chromium", "tor"],
        ["Development"] = ["developer", "ide", "compiler", "git", "sdk", "runtime", "dotnet", "python", "node", "java", "code editor", "terminal", "docker", "database", "api", "debugger", "cmake", "nuget", "rust", "golang", "kotlin", "unity", "jetbrains"],
        ["Gaming"] = ["game", "steam", "emulator", "launcher", "gaming", "playnite", "retroarch", "epic games", "minecraft", "controller"],
        ["Multimedia"] = ["media player", "video", "audio", "music", "codec", "stream", "vlc", "ffmpeg", "obs", "screen recorder", "image viewer", "editor", "photo", "podcast", "spotify", "mp3", "subtitle"],
        ["Productivity"] = ["office", "note", "todo", "task", "calendar", "pdf", "document", "spreadsheet", "markdown", "productivity", "obsidian", "notion", "task manager", "time tracking"],
        ["Communication"] = ["chat", "messenger", "discord", "slack", "teams", "zoom", "telegram", "whatsapp", "mail", "email", "voip", "signal"],
        ["Security"] = ["antivirus", "security", "vpn", "password", "encryption", "firewall", "malware", "bitwarden", "keepass", "authenticator", "privacy", "wireguard", "openvpn"],
        ["Utilities"] = ["utility", "archive", "compression", "zip", "file manager", "screenshot", "clipboard", "rename", "disk", "backup", "cleaner", "7zip", "everything"],
        ["Customization"] = ["theme", "wallpaper", "customiz", "desktop", "rainmeter", "skin", "icon pack", "taskbar", "shell"],
        ["System Tools"] = ["system", "driver", "monitor", "hardware", "benchmark", "process", "registry", "partition", "boot", "temperature", "cpu", "gpu", "fancontrol", "sysinternals"],
        ["Education"] = ["education", "learning", "anki", "flashcard", "study", "language learning", "dictionary", "math", "science"],
        ["AI Tools"] = [" ai ", "artificial intelligence", "llm", "machine learning", "ollama", "stable diffusion", "chatgpt", "copilot", "whisper", "transcription", "model"],
    };

    public static string DetectCategory(string name, string? description, IEnumerable<string>? tags = null)
    {
        var haystack = $" {name} {description} {string.Join(' ', tags ?? [])} ".ToLowerInvariant();
        var best = "Utilities";
        var bestScore = 0;
        foreach (var (category, keywords) in CategoryKeywords)
        {
            var score = keywords.Count(k => haystack.Contains(k, StringComparison.OrdinalIgnoreCase));
            if (score > bestScore)
            {
                bestScore = score;
                best = category;
            }
        }
        return best;
    }

    public static string FormatBytes(long? bytes)
    {
        if (bytes is null or <= 0) return "Unknown";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }

    [GeneratedRegex(@"^\d+(\.\d+)*([\-+._a-zA-Z0-9]*)$", RegexOptions.Compiled)]
    private static partial Regex VersionShapeRegex();

    /// <summary>
    /// Compares two version strings using semver-ish rules, tolerating leading 'v',
    /// build suffixes and non numeric segments. Returns positive when a &gt; b.
    /// </summary>
    public static int CompareVersions(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b)) return 0;
        if (string.IsNullOrWhiteSpace(a)) return -1;
        if (string.IsNullOrWhiteSpace(b)) return 1;

        var left = Tokenize(a);
        var right = Tokenize(b);
        var length = Math.Max(left.Count, right.Count);
        for (var i = 0; i < length; i++)
        {
            var l = i < left.Count ? left[i] : 0;
            var r = i < right.Count ? right[i] : 0;
            if (l != r) return l.CompareTo(r);
        }
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static List<int> Tokenize(string version)
    {
        var cleaned = version.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V')) cleaned = cleaned[1..];
        // Drop pre-release/build separators so "1.2.3-beta" compares as 1.2.3.
        var main = cleaned.Split('-', '+')[0];
        var parts = main.Split('.', '_', ' ');
        var result = new List<int>();
        foreach (var part in parts)
        {
            var digits = new string(part.TakeWhile(char.IsDigit).ToArray());
            result.Add(int.TryParse(digits, out var n) ? n : 0);
        }
        return result;
    }

    public static bool IsNewer(string? candidate, string? current)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(current)) return false;
        return CompareVersions(candidate, current) > 0;
    }

    public static PackageArchitecture ParseArchitecture(string? value) => value?.ToLowerInvariant() switch
    {
        "x64" or "amd64" or "x86_64" => PackageArchitecture.X64,
        "x86" or "i386" or "win32" or "ia32" => PackageArchitecture.X86,
        "arm64" or "aarch64" => PackageArchitecture.Arm64,
        "arm" => PackageArchitecture.Arm,
        "neutral" or "any" => PackageArchitecture.Neutral,
        _ => PackageArchitecture.Unknown,
    };

    public static PackageArchitecture HostArchitecture =>
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => PackageArchitecture.Arm64,
            System.Runtime.InteropServices.Architecture.X64 => PackageArchitecture.X64,
            System.Runtime.InteropServices.Architecture.X86 => PackageArchitecture.X86,
            System.Runtime.InteropServices.Architecture.Arm => PackageArchitecture.Arm,
            _ => PackageArchitecture.Unknown,
        };

    public static InstallerFormat DetectFormat(string? urlOrPath, string? contentType = null)
    {
        var value = (contentType ?? string.Empty).ToLowerInvariant();
        if (value.Contains("msi") || value.Contains("windowsinstaller")) return InstallerFormat.Msi;
        if (value.Contains("msix")) return InstallerFormat.Msix;
        if (value.Contains("appx")) return InstallerFormat.Appx;

        var path = (urlOrPath ?? string.Empty).Split('?')[0].ToLowerInvariant();
        if (path.EndsWith(".msi")) return InstallerFormat.Msi;
        if (path.EndsWith(".msix") || path.EndsWith(".msixbundle")) return InstallerFormat.Msix;
        if (path.EndsWith(".appx") || path.EndsWith(".appxbundle")) return InstallerFormat.Appx;
        if (path.EndsWith(".zip") || path.EndsWith(".7z") || path.EndsWith(".tar.gz")) return InstallerFormat.Zip;
        if (path.EndsWith(".exe")) return InstallerFormat.Exe;
        if (path.EndsWith(".ps1") || path.EndsWith(".bat") || path.EndsWith(".cmd")) return InstallerFormat.Script;
        return InstallerFormat.Unknown;
    }

    /// <summary>Trims markdown to a compact plain-text summary for cards and lists.</summary>
    public static string Summarize(string? text, int maxLength = 220)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var plain = Regex.Replace(text, @"\[([^\]]*)\]\([^)]*\)", "$1");
        plain = Regex.Replace(plain, @"[#*_>`]+", string.Empty);
        plain = Regex.Replace(plain, @"\s+", " ").Trim();
        return plain.Length <= maxLength ? plain : plain[..maxLength].TrimEnd() + "…";
    }

    public static string NormalizeId(string source, string packageId) =>
        $"{source}:{packageId}".ToLowerInvariant();
}
