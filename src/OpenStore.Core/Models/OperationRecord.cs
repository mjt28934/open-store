namespace OpenStore.Core.Models;

public enum UpdateOperationKind
{
    Install,
    Update,
    Uninstall,
}

public enum OperationStatus
{
    Pending,
    Downloading,
    Installing,
    Verifying,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>A single install/update/uninstall job tracked by the operation queue.</summary>
public sealed class OperationRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public UpdateOperationKind Kind { get; set; }
    public PackageSourceKind Source { get; set; }
    public string PackageId { get; set; } = string.Empty;
    public string PackageName { get; set; } = string.Empty;
    public string? Version { get; set; }

    public OperationStatus Status { get; set; } = OperationStatus.Pending;

    public double Progress { get; set; }

    /// <summary>Human readable phase, e.g. "Downloading 42%".</summary>
    public string StatusText { get; set; } = "Queued";

    public string? ErrorMessage { get; set; }
    public string? LogPath { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? CompletedAt { get; set; }

    public bool IsTerminal => Status is OperationStatus.Succeeded or OperationStatus.Failed or OperationStatus.Cancelled;
}

/// <summary>Persisted notification entry for the in-app activity feed.</summary>
public sealed class NotificationRecord
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Kind { get; set; } = "info";
    public bool IsRead { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>A configured software source (repository / package manager connection).</summary>
public sealed class SourceInfo
{
    public PackageSourceKind Kind { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public bool IsAvailable { get; set; }
    public string? Version { get; set; }
    public string? StatusText { get; set; }
    public string? DetailText { get; set; }
    public bool CanConfigure { get; set; }
    public int RepositoryCount { get; set; }
    public string Glyph { get; set; } = "\uE7B8";
    public bool IsBuiltIn { get; set; }
}

public sealed class CategoryInfo
{
    public string Name { get; set; } = string.Empty;
    public string Glyph { get; set; } = "\uE7B8";
    public string Description { get; set; } = string.Empty;
    public int Count { get; set; }
}
