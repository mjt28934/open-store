using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;

namespace OpenStore.Core.Data;

/// <summary>
/// Persistence for the package catalog cache, operation history and notifications.
/// All writes are serialized through a single DbContext factory so the SQLite file is
/// never opened by two connections at once.
/// </summary>
public sealed class CatalogRepository
{
    private readonly IDbContextFactory<StoreDbContext> _factory;
    private readonly ILogger<CatalogRepository> _logger;

    public CatalogRepository(IDbContextFactory<StoreDbContext> factory, ILogger<CatalogRepository> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    public string DatabasePath => Path.Combine(AppSettings.AppDataDirectory, "openstore.db");

    public async Task EnsureCreatedAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(AppSettings.AppDataDirectory);
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Database.EnsureCreatedAsync(ct).ConfigureAwait(false);
    }

    // --- catalog ---------------------------------------------------------

    public async Task UpsertPackagesAsync(IEnumerable<Package> packages, CancellationToken ct = default)
    {
        var now = DateTimeOffset.Now;
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        foreach (var package in packages)
        {
            var entry = await db.CatalogEntries.FindAsync([package.Id], ct).ConfigureAwait(false);
            if (entry is null)
            {
                entry = new CatalogEntry { Id = package.Id };
                db.CatalogEntries.Add(entry);
            }
            entry.Source = (int)package.Source;
            entry.PackageId = package.PackageId;
            entry.Name = package.Name;
            entry.SortKey = $"{package.Category}|{package.Source}";
            entry.Popularity = package.Popularity;
            entry.Payload = JsonSerializer.Serialize(package, JsonDefaults.Storage);
            entry.RefreshedAt = now;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Package>> GetCachedByCategoryAsync(string category, int limit, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var entries = await db.CatalogEntries
                .Where(e => e.SortKey.StartsWith(category))
                .OrderByDescending(e => e.Popularity)
                .Take(limit)
                .AsNoTracking()
                .ToListAsync(ct).ConfigureAwait(false);
            return Deserialize(entries);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Catalog read failed for {Category}", category);
            return [];
        }
    }

    public async Task<IReadOnlyList<Package>> GetRecentlyCachedAsync(int limit, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var entries = await db.CatalogEntries
                .OrderByDescending(e => e.RefreshedAt)
                .Take(limit)
                .AsNoTracking()
                .ToListAsync(ct).ConfigureAwait(false);
            return Deserialize(entries);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Catalog read failed");
            return [];
        }
    }

    public async Task<IReadOnlyList<Package>> SearchCacheAsync(string text, int limit, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var query = db.CatalogEntries.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(text))
            {
                var pattern = $"%{text.Trim()}%";
                query = query.Where(e => EF.Functions.Like(e.Name, pattern) || EF.Functions.Like(e.PackageId, pattern));
            }
            var entries = await query.OrderByDescending(e => e.Popularity).Take(limit).ToListAsync(ct).ConfigureAwait(false);
            return Deserialize(entries);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Catalog search failed");
            return [];
        }
    }

    private static IReadOnlyList<Package> Deserialize(IEnumerable<CatalogEntry> entries)
    {
        var packages = new List<Package>();
        foreach (var entry in entries)
        {
            try
            {
                if (JsonSerializer.Deserialize<Package>(entry.Payload, JsonDefaults.Storage) is { } package)
                {
                    packages.Add(package);
                }
            }
            catch { /* skip corrupt rows */ }
        }
        return packages;
    }

    public async Task<int> GetCatalogCountAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            return await db.CatalogEntries.CountAsync(ct).ConfigureAwait(false);
        }
        catch { return 0; }
    }

    public async Task ClearCatalogAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.CatalogEntries.ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    // --- operations ------------------------------------------------------

    public async Task LogOperationAsync(OperationRecord record, bool success, string? message, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            db.OperationLogs.Add(new OperationLog
            {
                OperationId = record.Id,
                Kind = record.Kind.ToString(),
                PackageId = record.PackageId,
                PackageName = record.PackageName,
                Source = record.Source.ToString(),
                Success = success,
                Message = message,
                LogPath = record.LogPath,
                CreatedAt = DateTimeOffset.Now,
            });

            if (success && record.Kind is UpdateOperationKind.Install or UpdateOperationKind.Update)
            {
                db.RecentActivity.Add(new RecentActivity
                {
                    Kind = record.Kind == UpdateOperationKind.Install ? "install" : "update",
                    PackageId = record.PackageId,
                    PackageName = record.PackageName,
                    Source = record.Source.ToString(),
                    OccurredAt = DateTimeOffset.Now,
                });
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not log operation");
        }
    }

    public async Task<IReadOnlyList<RecentActivity>> GetRecentActivityAsync(int limit, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            return await db.RecentActivity
                .OrderByDescending(a => a.OccurredAt)
                .Take(limit)
                .AsNoTracking()
                .ToListAsync(ct).ConfigureAwait(false);
        }
        catch { return []; }
    }

    public async Task<IReadOnlyList<OperationLog>> GetOperationLogsAsync(int limit, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            return await db.OperationLogs
                .OrderByDescending(o => o.CreatedAt)
                .Take(limit)
                .AsNoTracking()
                .ToListAsync(ct).ConfigureAwait(false);
        }
        catch { return []; }
    }

    // --- notifications ---------------------------------------------------

    public async Task AddNotificationAsync(string title, string message, string kind, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            db.Notifications.Add(new NotificationEntity
            {
                Title = title,
                Message = message,
                Kind = kind,
                CreatedAt = DateTimeOffset.Now,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not store notification");
        }
    }

    public async Task<IReadOnlyList<NotificationRecord>> GetNotificationsAsync(int limit, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var rows = await db.Notifications.OrderByDescending(n => n.CreatedAt).Take(limit).AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            return rows.Select(n => new NotificationRecord
            {
                Id = n.Id,
                Title = n.Title,
                Message = n.Message,
                Kind = n.Kind,
                IsRead = n.IsRead,
                CreatedAt = n.CreatedAt,
            }).ToList();
        }
        catch { return []; }
    }

    public async Task<int> GetUnreadNotificationCountAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            return await db.Notifications.CountAsync(n => !n.IsRead, ct).ConfigureAwait(false);
        }
        catch { return 0; }
    }

    public async Task MarkNotificationsReadAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await db.Notifications.Where(n => !n.IsRead).ExecuteUpdateAsync(s => s.SetProperty(n => n.IsRead, true), ct).ConfigureAwait(false);
        }
        catch { /* non fatal */ }
    }
}
