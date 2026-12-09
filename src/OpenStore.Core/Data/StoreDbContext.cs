using Microsoft.EntityFrameworkCore;
using OpenStore.Core.Models;

namespace OpenStore.Core.Data;

/// <summary>SQLite-backed application data. Soft-deleted catalog entries are kept for offline browsing.</summary>
public sealed class StoreDbContext : DbContext
{
    public StoreDbContext(DbContextOptions<StoreDbContext> options) : base(options) { }

    public DbSet<CatalogEntry> CatalogEntries => Set<CatalogEntry>();
    public DbSet<OperationLog> OperationLogs => Set<OperationLog>();
    public DbSet<NotificationEntity> Notifications => Set<NotificationEntity>();
    public DbSet<RecentActivity> RecentActivity => Set<RecentActivity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CatalogEntry>(entity =>
        {
            entity.ToTable("CatalogEntries");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Source);
            entity.HasIndex(e => e.SortKey);
            entity.Property(e => e.Id).HasMaxLength(300);
            entity.Property(e => e.Name).HasMaxLength(400);
            entity.Property(e => e.Payload).IsRequired();
        });

        modelBuilder.Entity<OperationLog>(entity =>
        {
            entity.ToTable("OperationLogs");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.CreatedAt);
        });

        modelBuilder.Entity<NotificationEntity>(entity =>
        {
            entity.ToTable("Notifications");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.CreatedAt);
        });

        modelBuilder.Entity<RecentActivity>(entity =>
        {
            entity.ToTable("RecentActivity");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.OccurredAt);
        });

        base.OnModelCreating(modelBuilder);
    }
}

/// <summary>Cached, normalized package metadata so Discover and Home render instantly on startup.</summary>
public sealed class CatalogEntry
{
    public string Id { get; set; } = string.Empty;
    public int Source { get; set; }
    public string PackageId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string SortKey { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
    public DateTimeOffset RefreshedAt { get; set; }
    public double Popularity { get; set; }
}

public sealed class OperationLog
{
    public long Id { get; set; }
    public string OperationId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string PackageId { get; set; } = string.Empty;
    public string PackageName { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string? Message { get; set; }
    public string? LogPath { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class NotificationEntity
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Kind { get; set; } = "info";
    public bool IsRead { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Recently installed / updated apps so Home can show real history.</summary>
public sealed class RecentActivity
{
    public long Id { get; set; }
    public string Kind { get; set; } = string.Empty; // install | update | uninstall
    public string PackageId { get; set; } = string.Empty;
    public string PackageName { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string? Payload { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}
