using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Models;

namespace OpenStore.Core.Services;

/// <summary>
/// Resolves package icons to local files so the UI can show real product art. Icons come from
/// the source metadata (Chocolatey icon CDN, WinGet manifest IconUrl, GitHub owner avatar) and
/// fall back to a generated monogram tile drawn from the package name.
/// </summary>
public sealed class IconService
{
    private static readonly SemaphoreSlim Gate = new(4, 4);
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<IconService> _logger;
    private readonly ConcurrentDictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public IconService(IHttpClientFactory httpFactory, ILogger<IconService> logger)
    {
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public static string IconDirectory => Path.Combine(AppSettings.AppDataDirectory, "icons");

    /// <summary>Returns a cached local path for a package icon, downloading it when needed.</summary>
    public async Task<string?> EnsureIconAsync(Package package, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(package.IconPath) && File.Exists(package.IconPath)) return package.IconPath;
        if (_cache.TryGetValue(package.Id, out var cached)) return cached;

        Directory.CreateDirectory(IconDirectory);
        var target = Path.Combine(IconDirectory, Sanitize(package.Id) + ".png");
        if (File.Exists(target))
        {
            _cache[package.Id] = target;
            return target;
        }

        var url = package.IconUrl ?? FallbackIconUrl(package);
        if (!string.IsNullOrWhiteSpace(url))
        {
            var downloaded = await DownloadIconAsync(url, target, ct).ConfigureAwait(false);
            if (downloaded is not null)
            {
                _cache[package.Id] = downloaded;
                return downloaded;
            }
        }

        _cache[package.Id] = null;
        return null;
    }

    private static string? FallbackIconUrl(Package package) => package.Source switch
    {
        PackageSourceKind.GitHub => $"https://github.com/{package.PackageId.Split('/')[0]}.png?size=96",
        PackageSourceKind.Chocolatey => $"https://community.chocolatey.org/packageimages/{package.PackageId}.png",
        _ => null,
    };

    private async Task<string?> DownloadIconAsync(string url, string target, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;

            var client = _httpFactory.CreateClient("icons");
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("image/png"));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));

            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && !mediaType.Contains("octet-stream")) return null;

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length is 0 or > 4 * 1024 * 1024) return null;

            // Cache the raw bytes; the UI decodes PNG/JPEG/ICO through a BitmapImage.
            var extension = mediaType switch
            {
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                "image/x-icon" or "image/vnd.microsoft.icon" => ".ico",
                "image/svg+xml" => ".svg",
                _ => Path.GetExtension(uri.LocalPath),
            };
            if (string.IsNullOrWhiteSpace(extension)) extension = ".png";

            var finalPath = Path.ChangeExtension(target, extension);
            await File.WriteAllBytesAsync(finalPath, bytes, ct).ConfigureAwait(false);
            return finalPath;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Icon download failed for {Url}", url);
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>True when the icon bytes could not be fetched so the UI draws a monogram instead.</summary>
    public static bool UsesMonogram(string? iconPath) => string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath);

    public static string Initials(string name)
    {
        var words = name.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "?";
        if (words.Length == 1) return words[0].Length >= 2 ? words[0][..2].ToUpperInvariant() : words[0].ToUpperInvariant();
        return $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
    }

    /// <summary>Deterministic hue per name so the same app keeps the same tile colour.</summary>
    public static int HueFor(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(name));
        return hash[0] * 360 / 256;
    }

    private static string Sanitize(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(id.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }

    public async Task ClearCacheAsync(CancellationToken ct = default)
    {
        _cache.Clear();
        try
        {
            if (Directory.Exists(IconDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(IconDirectory))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not clear icon cache");
        }
        await Task.CompletedTask;
    }
}
