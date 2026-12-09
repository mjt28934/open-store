using System.Text.Json;
using System.Text.RegularExpressions;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;

namespace OpenStore.Core.Sources;

/// <summary>Classifies GitHub release assets. Kept separate so it is unit testable.</summary>
public static partial class GitHubClassifier
{
    private static readonly string[] WindowsTokens =
    [
        "windows", "win32", "win64", "win-", ".exe", ".msi", ".msix", "setup", "installer", "desktop", "winget", "portable"
    ];

    private static readonly string[] NonWindowsTokens =
    [
        "linux", "darwin", "macos", "osx", "ubuntu", "debian", "freebsd", ".deb", ".rpm", ".apk", ".dmg", ".pkg", "android", "ios"
    ];

    /// <summary>
    /// Repositories that collect links rather than ship software. They rank high by stars and
    /// would otherwise dominate a browse shelf with entries that cannot be installed.
    /// </summary>
    private static readonly string[] ListTokens =
    [
        "curated list", "awesome list", "a list of ", "list of free", "list of awesome",
        "collection of resources", "resources for", "cheat sheet", "cheatsheet", "tutorial"
    ];

    public static (string Category, bool IsLikelyWindows) Classify(string name, string? description, IEnumerable<string> topics)
    {
        var haystack = $" {name} {description} {string.Join(' ', topics)} ".ToLowerInvariant();
        if (name.StartsWith("awesome-", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-list", StringComparison.OrdinalIgnoreCase) ||
            ListTokens.Any(token => haystack.Contains(token, StringComparison.OrdinalIgnoreCase)))
        {
            return (PackageMetadata.DetectCategory(name, description, topics), false);
        }

        var windowsScore = WindowsTokens.Count(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
        var otherScore = NonWindowsTokens.Count(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
        var looksCrossPlatform = haystack.Contains("cross-platform") || haystack.Contains("linux") || haystack.Contains("macos");
        var isWindows = windowsScore > 0 || looksCrossPlatform || otherScore == 0;

        return (PackageMetadata.DetectCategory(name, description, topics), isWindows);
    }

    public sealed record Asset(string Name, string Url, long Size, string? Sha256, PackageArchitecture Architecture, InstallerFormat Format, int Score);

    /// <summary>
    /// Chooses the best Windows artifact from a release: installers beat archives, matching
    /// architecture beats neutral, x64 is the fallback on x64 hosts.
    /// </summary>
    public static Asset? PickInstaller(IReadOnlyList<JsonElement> assets, PackageArchitecture host)
    {
        var candidates = new List<Asset>();
        foreach (var asset in assets)
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

            var lower = name.ToLowerInvariant();
            if (NonWindowsTokens.Any(t => lower.Contains(t, StringComparison.Ordinal))) continue;
            if (lower.EndsWith(".sha256") || lower.EndsWith(".sha512") || lower.Contains("checksum") || lower.Contains("changelog")) continue;

            var format = PackageMetadata.DetectFormat(lower);
            if (format == InstallerFormat.Unknown) continue;
            if (format == InstallerFormat.Script) continue; // never auto-run release scripts

            var arch = DetectArchitecture(lower, host);
            var score = format switch
            {
                InstallerFormat.Msix or InstallerFormat.Appx => 100,
                InstallerFormat.Msi => 90,
                InstallerFormat.Exe => 80,
                InstallerFormat.Zip => 40,
                _ => 10,
            };

            if (arch == host) score += 25;
            else if (arch == PackageArchitecture.Neutral) score += 10;
            else if (arch == PackageArchitecture.X64 && host is PackageArchitecture.X64) score += 20;
            else if (arch is PackageArchitecture.X86 or PackageArchitecture.Arm) score -= 25;

            if (lower.Contains("setup") || lower.Contains("installer")) score += 8;
            if (lower.Contains("portable")) score -= 4;
            if (lower.Contains("debug") || lower.Contains("symbols")) score -= 40;
            if (lower.Contains("arm64") && host != PackageArchitecture.Arm64) score -= 20;

            var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var sizeValue) ? sizeValue : 0L;
            var digest = asset.TryGetProperty("digest", out var dg) ? ParseDigest(dg.GetString()) : null;

            candidates.Add(new Asset(name, url, size, digest, arch, format, score));
        }

        return candidates.OrderByDescending(c => c.Score).ThenByDescending(c => c.Size).FirstOrDefault();
    }

    internal static string? ParseDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        // GitHub returns "sha256:abcdef..." for assets uploaded after mid-2025.
        if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            return digest["sha256:".Length..].Trim();
        }
        return null;
    }

    public static PackageArchitecture DetectArchitecture(string fileName, PackageArchitecture host)
    {
        if (fileName.Contains("arm64") || fileName.Contains("aarch64")) return PackageArchitecture.Arm64;
        if (fileName.Contains("x86_64") || fileName.Contains("x64") || fileName.Contains("amd64") || fileName.Contains("win64")) return PackageArchitecture.X64;
        if (fileName.Contains("win32") || fileName.Contains("x86") || fileName.Contains("i386") || fileName.Contains("ia32")) return PackageArchitecture.X86;
        if (fileName.Contains("arm") && !fileName.Contains("arm64")) return PackageArchitecture.Arm;
        return PackageArchitecture.Neutral;
    }
}
