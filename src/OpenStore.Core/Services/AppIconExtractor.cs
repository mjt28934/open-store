using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Models;

namespace OpenStore.Core.Services;

/// <summary>
/// Extracts the icon embedded in an installed application's executable or .ico file and caches
/// it as PNG. Installed entries point at .exe paths, which XAML cannot decode directly, so this
/// converts them once and reuses the result on every later launch.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AppIconExtractor
{
    private readonly ILogger<AppIconExtractor> _logger;

    public AppIconExtractor(ILogger<AppIconExtractor> logger) => _logger = logger;

    public static string CacheDirectory => Path.Combine(IconService.IconDirectory, "apps");

    /// <summary>
    /// Fills <see cref="InstalledApp.IconPath"/> with a cached PNG for each app that resolves to a
    /// local executable or icon file. Apps without art are left alone so the UI draws a monogram.
    /// </summary>
    public async Task EnsureIconsAsync(IEnumerable<InstalledApp> apps, int limit = 40, CancellationToken ct = default)
    {
        var pending = apps
            .Where(a => string.IsNullOrWhiteSpace(a.IconPath) || !File.Exists(a.IconPath))
            .Where(a => !string.IsNullOrWhiteSpace(a.ExecutePath) || !string.IsNullOrWhiteSpace(a.DisplayIcon))
            .Take(limit)
            .ToList();

        if (pending.Count == 0) return;

        await Task.Run(() =>
        {
            foreach (var app in pending)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    var png = Extract(app);
                    if (png is not null) app.IconPath = png;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not extract an icon for {Name}", app.Name);
                }
            }
        }, ct).ConfigureAwait(false);
    }

    private string? Extract(InstalledApp app)
    {
        var source = ResolveSource(app);
        if (source is null) return null;

        Directory.CreateDirectory(CacheDirectory);
        var target = Path.Combine(CacheDirectory, Hash(source) + ".png");
        if (File.Exists(target)) return target;

        if (source.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
        {
            using var icon = new Icon(source);
            return Write(icon, target);
        }

        using var extracted = Icon.ExtractAssociatedIcon(source);
        return extracted is null ? null : Write(extracted, target);
    }

    private static string? ResolveSource(InstalledApp app)
    {
        // Prefer an executable because it carries the application icon; .ico files work too.
        if (!string.IsNullOrWhiteSpace(app.ExecutePath) && File.Exists(app.ExecutePath)) return app.ExecutePath;

        var display = app.DisplayIcon;
        if (string.IsNullOrWhiteSpace(display)) return null;
        if (File.Exists(display) && (display.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                                     display.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)))
        {
            return display;
        }
        return null;
    }

    private string? Write(Icon icon, string target)
    {
        using var bitmap = icon.ToBitmap();
        using var stream = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        bitmap.Save(stream, ImageFormat.Png);
        return target;
    }

    private static string Hash(string path)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
        return Convert.ToHexString(bytes, 0, 12).ToLowerInvariant();
    }
}
