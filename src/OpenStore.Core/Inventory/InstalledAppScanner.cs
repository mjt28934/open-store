using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.Core.Inventory;

/// <summary>
/// Detects installed applications from several overlapping sources and merges them into a
/// single de-duplicated list. Priority when the same app appears twice:
/// package-manager identity &gt; registry identity, because managers hold the id needed for updates.
/// </summary>
public sealed class InstalledAppScanner
{
    private static readonly string[] UninstallKeys =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications",
    ];

    /// <summary>
    /// A full inventory costs several seconds (WinGet, Scoop and Chocolatey are all invoked), and
    /// the shell asks for it from more than one place. Results are reused briefly and concurrent
    /// callers share a single in-flight scan instead of launching competing processes.
    /// </summary>
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private readonly ProcessRunner _runner;
    private readonly Services.SettingsService _settings;
    private readonly ILogger<InstalledAppScanner> _logger;
    private readonly object _cacheGate = new();
    private readonly Dictionary<bool, CacheEntry> _cache = new();
    private readonly Dictionary<bool, IReadOnlyList<InstalledApp>> _lastGood = new();

    public InstalledAppScanner(ProcessRunner runner, Services.SettingsService settings, ILogger<InstalledAppScanner> logger)
    {
        _runner = runner;
        _settings = settings;
        _logger = logger;
    }

    private sealed record CacheEntry(DateTimeOffset At, Task<IReadOnlyList<InstalledApp>> Task);

    /// <summary>Last successful inventory, used for instant paint while a fresh scan runs.</summary>
    public IReadOnlyList<InstalledApp>? LastSnapshot(bool includePackageManagers) =>
        _lastGood.TryGetValue(includePackageManagers, out var apps) ? apps : null;

    public async Task<IReadOnlyList<InstalledApp>> ScanAsync(bool includePackageManagers, IProgress<string>? progress = null, CancellationToken ct = default, bool force = false)
    {
        Task<IReadOnlyList<InstalledApp>> task;
        Task<IReadOnlyList<InstalledApp>>? cachedTask = null;
        lock (_cacheGate)
        {
            if (!force && _cache.TryGetValue(includePackageManagers, out var entry) &&
                DateTimeOffset.Now - entry.At < CacheLifetime)
            {
                cachedTask = entry.Task;
                task = entry.Task;
            }
            else
            {
                task = ScanCoreAsync(includePackageManagers, progress, ct);
                _cache[includePackageManagers] = new CacheEntry(DateTimeOffset.Now, task);
            }
        }

        if (cachedTask is not null)
        {
            return await cachedTask.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // Never cache a failed or cancelled scan; the next caller should try again.
            lock (_cacheGate)
            {
                if (_cache.TryGetValue(includePackageManagers, out var entry) && ReferenceEquals(entry.Task, task))
                {
                    _cache.Remove(includePackageManagers);
                }
            }
            throw;
        }
    }

    private async Task<IReadOnlyList<InstalledApp>> ScanCoreAsync(bool includePackageManagers, IProgress<string>? progress, CancellationToken ct)
    {
        var collected = new List<InstalledApp>();

        progress?.Report("Reading installed programs...");
        collected.AddRange(await Task.Run(ReadRegistry, ct).ConfigureAwait(false));

        if (includePackageManagers)
        {
            if (_settings.Current.EnableWinGet)
            {
                progress?.Report("Checking WinGet packages...");
                collected.AddRange(await ReadWinGetAsync(ct).ConfigureAwait(false));
            }

            if (_settings.Current.EnableScoop)
            {
                progress?.Report("Checking Scoop applications...");
                collected.AddRange(await ReadScoopAsync(ct).ConfigureAwait(false));
            }

            if (_settings.Current.EnableChocolatey)
            {
                progress?.Report("Checking Chocolatey packages...");
                collected.AddRange(await ReadChocolateyAsync(ct).ConfigureAwait(false));
            }
        }

        progress?.Report("Merging results...");
        var merged = Deduplicate(collected);
        _lastGood[includePackageManagers] = merged;
        return merged;
    }

    // --- registry ---------------------------------------------------------

    internal List<InstalledApp> ReadRegistry()
    {
        var results = new List<InstalledApp>();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                foreach (var subKey in UninstallKeys.Take(2))
                {
                    try
                    {
                        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                        using var uninstall = baseKey.OpenSubKey(subKey);
                        if (uninstall is null) continue;

                        foreach (var name in uninstall.GetSubKeyNames())
                        {
                            ctCheck();
                            using var entry = uninstall.OpenSubKey(name);
                            if (entry is null) continue;

                            var displayName = entry.GetValue("DisplayName") as string;
                            if (string.IsNullOrWhiteSpace(displayName)) continue;

                            // Hide system components and updates, the way Settings > Apps does.
                            if (entry.GetValue("SystemComponent") is int sc && sc == 1) continue;
                            if (entry.GetValue("ParentKeyName") is string parent && parent.Length > 0) continue;
                            if (entry.GetValue("ReleaseType") is string release && (release.Contains("Update") || release.Contains("Hotfix"))) continue;
                            if (displayName.StartsWith("KB", StringComparison.OrdinalIgnoreCase) && displayName.Length <= 10) continue;

                            var version = entry.GetValue("DisplayVersion") as string ?? string.Empty;
                            var publisher = entry.GetValue("Publisher") as string ?? string.Empty;
                            var location = entry.GetValue("InstallLocation") as string;
                            var icon = entry.GetValue("DisplayIcon") as string;
                            var uninstallCommand = entry.GetValue("UninstallString") as string ?? entry.GetValue("QuietUninstallString") as string;
                            var productCode = name.Trim();

                            long? sizeKb = entry.GetValue("EstimatedSize") is int size ? size : null;
                            DateTimeOffset? installed = null;
                            if (entry.GetValue("InstallDate") is string date && date.Length == 8 &&
                                DateTime.TryParseExact(date, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var parsed))
                            {
                                installed = new DateTimeOffset(parsed);
                            }

                            var app = new InstalledApp
                            {
                                Id = $"registry:{NormalizeKey(productCode)}",
                                Name = displayName.Trim(),
                                Publisher = publisher,
                                Version = version,
                                Source = InstalledSourceKind.Registry,
                                InstallLocation = CleanPath(location),
                                DisplayIcon = CleanPath(icon),
                                UninstallString = uninstallCommand,
                                ProductCode = productCode.StartsWith('{') ? productCode : null,
                                RegistryKey = $"{hive}\\{subKey}\\{name}",
                                EstimatedSize = sizeKb * 1024,
                                InstalledAt = installed,
                                IconPath = TryResolveIcon(CleanPath(icon)),
                            };
                            app.ExecutePath = ResolveExecutePath(app);
                            results.Add(app);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Registry scan failed for {Hive} {View} {Key}", hive, view, subKey);
                    }
                }
            }
        }

        return results;

        void ctCheck() { /* registry walk is synchronous and fast; cancellation handled by caller */ }
    }

    private static string NormalizeKey(string value) => value.Replace('\\', '/').ToLowerInvariant();

    internal static string? CleanPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim().Trim('"');
        // DisplayIcon is often "C:\path\app.exe,0" or "C:\path\app.exe,-101".
        var comma = value.LastIndexOf(',');
        if (comma > 2 && int.TryParse(value[(comma + 1)..].Trim(), out _))
        {
            value = value[..comma].Trim().Trim('"');
        }
        return value.Length == 0 ? null : Environment.ExpandEnvironmentVariables(value);
    }

    private static string? TryResolveIcon(string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return null;
        try
        {
            if (File.Exists(iconPath)) return iconPath;
            // Some entries point at a directory.
            if (Directory.Exists(iconPath))
            {
                var exe = Directory.EnumerateFiles(iconPath, "*.exe", SearchOption.TopDirectoryOnly).FirstOrDefault();
                return exe;
            }
        }
        catch { }
        return null;
    }

    private static string? ResolveExecutePath(InstalledApp app)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(app.DisplayIcon) && app.DisplayIcon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(app.DisplayIcon))
            {
                return app.DisplayIcon;
            }
            if (!string.IsNullOrWhiteSpace(app.InstallLocation) && Directory.Exists(app.InstallLocation))
            {
                // Prefer an exe whose name matches the display name tokens.
                var exes = Directory.EnumerateFiles(app.InstallLocation, "*.exe", SearchOption.TopDirectoryOnly).ToList();
                if (exes.Count == 0) return null;
                var token = new string(app.Name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                return exes.FirstOrDefault(e =>
                {
                    var fileName = new string(Path.GetFileNameWithoutExtension(e).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                    return token.Length > 2 && fileName.Length > 2 && (token.Contains(fileName) || fileName.Contains(token));
                }) ?? null;
            }
        }
        catch { }
        return null;
    }

    // --- package managers -------------------------------------------------

    private async Task<List<InstalledApp>> ReadWinGetAsync(CancellationToken ct)
    {
        var results = new List<InstalledApp>();
        var output = await _runner.RunAsync("winget.exe",
            ["list", "--accept-source-agreements", "--disable-interactivity"],
            TimeSpan.FromMinutes(2), "winget-list", ct).ConfigureAwait(false);
        if (!output.Success) return results;

        foreach (var row in TerminalText.ParseTable(output.StandardOutput))
        {
            if (row.Length < 3) continue;
            var id = row[1];
            var source = row.Length > 4 ? row[4] : string.Empty;
            if (string.IsNullOrWhiteSpace(id)) continue;

            var isStore = id.StartsWith("XP", StringComparison.OrdinalIgnoreCase) || id.Length == 12 && !id.Contains('.');
            var isRegistry = id.StartsWith("ARP\\", StringComparison.OrdinalIgnoreCase) || id.StartsWith("MSIX\\", StringComparison.OrdinalIgnoreCase);
            if (isRegistry) continue; // registry scan already covers these, with better metadata

            results.Add(new InstalledApp
            {
                Id = isStore ? $"store:{id.ToLowerInvariant()}" : $"winget:{id.ToLowerInvariant()}",
                Name = row[0],
                Version = row[2],
                Source = isStore ? InstalledSourceKind.MicrosoftStore : InstalledSourceKind.WinGet,
                PackageId = id,
                UpdateAvailable = row.Length > 3 && !string.IsNullOrWhiteSpace(row[3]),
                LatestVersion = row.Length > 3 && !string.IsNullOrWhiteSpace(row[3]) ? row[3] : null,
            });
        }
        return results;
    }

    private async Task<List<InstalledApp>> ReadScoopAsync(CancellationToken ct)
    {
        var results = new List<InstalledApp>();
        var output = await _runner.RunAsync("scoop.cmd", ["list"], TimeSpan.FromSeconds(60), "scoop-list", ct).ConfigureAwait(false);
        if (!output.Success) return results;

        foreach (var line in TerminalText.Lines(output.StandardOutput))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (parts[0].Equals("Name", StringComparison.OrdinalIgnoreCase)) continue;
            var name = parts[0];
            results.Add(new InstalledApp
            {
                Id = $"scoop:{name.ToLowerInvariant()}",
                Name = name,
                Version = parts[1],
                Source = InstalledSourceKind.Scoop,
                PackageId = name,
            });
        }
        return results;
    }

    private async Task<List<InstalledApp>> ReadChocolateyAsync(CancellationToken ct)
    {
        var results = new List<InstalledApp>();
        var output = await _runner.RunAsync("choco.exe", ["list", "--limit-output", "--no-progress"], TimeSpan.FromSeconds(90), "choco-list", ct).ConfigureAwait(false);
        if (!output.Success) return results;

        foreach (var line in TerminalText.Lines(output.StandardOutput))
        {
            var parts = line.Split('|');
            if (parts.Length < 2) continue;
            var name = parts[0].Trim();
            if (name.Length == 0 || name.Equals("Chocolatey", StringComparison.OrdinalIgnoreCase)) continue;
            results.Add(new InstalledApp
            {
                Id = $"chocolatey:{name.ToLowerInvariant()}",
                Name = name,
                Version = parts[1].Trim(),
                Source = InstalledSourceKind.Chocolatey,
                PackageId = name,
            });
        }
        return results;
    }

    // --- de-duplication ---------------------------------------------------

    /// <summary>
    /// Collapses entries that describe the same product. Managers win over raw registry rows
    /// so the resulting entry can still be updated or uninstalled through that manager.
    /// </summary>
    public static IReadOnlyList<InstalledApp> Deduplicate(IEnumerable<InstalledApp> apps)
    {
        // Pass 1: exact identity (same package id or product code).
        var byIdentity = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps.OrderBy(a => Priority(a.Source)))
        {
            var identity = IdentityKey(app);
            if (byIdentity.TryGetValue(identity, out var existing))
            {
                Merge(existing, app);
                continue;
            }
            byIdentity[identity] = app;
        }

        // Pass 2: the same product often appears as a package-manager row and a registry row
        // with no shared id ("Git" vs "Git.Git"). Fold by normalized display name, keeping
        // genuinely different products apart by comparing publishers.
        var byName = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in byIdentity.Values.OrderBy(a => Priority(a.Source)))
        {
            var key = NameKey(app);
            if (!byName.TryGetValue(key, out var existing))
            {
                byName[key] = app;
                continue;
            }

            if (PublishersConflict(existing, app))
            {
                // Same name, different vendor: keep both, disambiguated by publisher.
                byName[key + "|" + PublisherToken(app)] = app;
                continue;
            }

            var winner = Priority(app.Source) < Priority(existing.Source) ? app : existing;
            var loser = ReferenceEquals(winner, app) ? existing : app;
            Merge(winner, loser);
            byName[key] = winner;
        }

        return byName.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static void Merge(InstalledApp target, InstalledApp other)
    {
        target.InstallLocation ??= other.InstallLocation;
        target.ExecutePath ??= other.ExecutePath;
        target.IconPath ??= other.IconPath;
        target.DisplayIcon ??= other.DisplayIcon;
        target.Publisher = string.IsNullOrWhiteSpace(target.Publisher) ? other.Publisher : target.Publisher;
        target.EstimatedSize ??= other.EstimatedSize;
        target.UninstallString ??= other.UninstallString;
        target.ProductCode ??= other.ProductCode;
        target.RegistryKey ??= other.RegistryKey;
        target.LatestVersion ??= other.LatestVersion;
        target.InstalledAt ??= other.InstalledAt;
        target.UpdateAvailable |= other.UpdateAvailable;
    }

    private static bool PublishersConflict(InstalledApp a, InstalledApp b)
    {
        var left = PublisherToken(a);
        var right = PublisherToken(b);
        if (left.Length == 0 || right.Length == 0) return false;
        return !left.Equals(right, StringComparison.OrdinalIgnoreCase);
    }

    private static string PublisherToken(InstalledApp app)
    {
        if (string.IsNullOrWhiteSpace(app.Publisher)) return string.Empty;
        var token = app.Publisher.Split([' ', ',', '.', '-'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        token = new string(token.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return token is "the" or "inc" or "microsoft" ? string.Empty : token;
    }

    private static string NameKey(InstalledApp app) => "name:" + NormalizeName(app.Name);

    private static int Priority(InstalledSourceKind kind) => kind switch
    {
        InstalledSourceKind.MicrosoftStore => 0,
        InstalledSourceKind.WinGet => 1,
        InstalledSourceKind.Scoop => 2,
        InstalledSourceKind.Chocolatey => 3,
        _ => 4,
    };

    private static string IdentityKey(InstalledApp app)
    {
        if (!string.IsNullOrWhiteSpace(app.PackageId))
        {
            return "pkg:" + app.PackageId.ToLowerInvariant();
        }
        if (!string.IsNullOrWhiteSpace(app.ProductCode))
        {
            return "code:" + app.ProductCode.ToLowerInvariant();
        }
        return "name:" + NormalizeName(app.Name);
    }

    private static string NormalizeName(string name)
    {
        var cleaned = Regex.Replace(name, @"\b(x64|x86|64-bit|32-bit|version|v)\b", string.Empty, RegexOptions.IgnoreCase);
        // Drop a trailing version token so "Lively Wallpaper 2.2.1.0" matches "Lively Wallpaper".
        cleaned = Regex.Replace(cleaned, @"\s+\d+(\.\d+)+[\w\-]*\s*$", string.Empty);
        cleaned = Regex.Replace(cleaned, @"[^a-zA-Z0-9]", string.Empty);
        return cleaned.ToLowerInvariant();
    }

    /// <summary>Launches an installed app through its executable, or its shell association.</summary>
    public static bool TryLaunch(InstalledApp app, ILogger logger)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(app.ExecutePath) && File.Exists(app.ExecutePath))
            {
                Process.Start(new ProcessStartInfo(app.ExecutePath) { UseShellExecute = true });
                return true;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not launch {Name}", app.Name);
        }
        return false;
    }

    public static bool TryOpenLocation(InstalledApp app, ILogger logger)
    {
        try
        {
            var location = !string.IsNullOrWhiteSpace(app.InstallLocation) && Directory.Exists(app.InstallLocation)
                ? app.InstallLocation
                : !string.IsNullOrWhiteSpace(app.ExecutePath) && File.Exists(app.ExecutePath)
                    ? Path.GetDirectoryName(app.ExecutePath)
                    : null;

            if (location is null) return false;
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { location }, UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open location for {Name}", app.Name);
            return false;
        }
    }
}
