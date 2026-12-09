using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;

namespace OpenStore.Core.Services;

/// <summary>
/// Remembers the last successfully resolved Home shelves so the dashboard has real content the
/// moment the window opens, while a fresh copy loads behind it. Resolving a shelf means running
/// several package manager lookups that can take half a minute on a cold index, which is far too
/// long to leave the page empty.
/// </summary>
public sealed class ShelfCache
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);
    private readonly ILogger<ShelfCache> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ShelfCache(ILogger<ShelfCache> logger) => _logger = logger;

    public static string CachePath => Path.Combine(AppSettings.AppDataDirectory, "shelves.json");

    public sealed record Snapshot(
        DateTimeOffset SavedAt,
        IReadOnlyList<Package> Featured,
        IReadOnlyList<Package> Popular)
    {
        public bool IsFresh => DateTimeOffset.Now - SavedAt < MaxAge;
    }

    public async Task<Snapshot?> ReadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(CachePath)) return null;

            var json = await File.ReadAllTextAsync(CachePath, ct).ConfigureAwait(false);
            var snapshot = JsonSerializer.Deserialize<Snapshot>(json, JsonDefaults.Storage);
            if (snapshot is null || snapshot.Featured.Count == 0) return null;
            return snapshot;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the shelf cache");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task WriteAsync(IEnumerable<Package> featured, IEnumerable<Package> popular, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = new Snapshot(
                DateTimeOffset.Now,
                featured.ToList(),
                popular.ToList());

            Directory.CreateDirectory(AppSettings.AppDataDirectory);
            var temp = CachePath + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(snapshot, JsonDefaults.Storage), ct).ConfigureAwait(false);

            if (File.Exists(CachePath)) File.Replace(temp, CachePath, null, ignoreMetadataErrors: true);
            else File.Move(temp, CachePath);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not write the shelf cache");
        }
        finally
        {
            _gate.Release();
        }
    }
}
