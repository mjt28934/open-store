using OpenStore.Core.Models;

namespace OpenStore.Core.Services;

/// <summary>
/// A package source integration. Sources are stateless services registered in DI and
/// selected by the <see cref="PackageSourceKind"/> they report.
/// </summary>
public interface IPackageSource
{
    PackageSourceKind Kind { get; }
    string DisplayName { get; }

    /// <summary>Cheap availability probe used when populating the Sources page.</summary>
    Task<SourceInfo> GetStatusAsync(CancellationToken ct = default);

    Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default);

    Task<Package?> GetDetailsAsync(string packageId, CancellationToken ct = default);

    Task<IReadOnlyList<string>> GetVersionsAsync(string packageId, CancellationToken ct = default);

    Task<InstallRequest> PrepareInstallAsync(InstallRequest request, CancellationToken ct = default);

    Task<InstallResult> InstallAsync(InstallRequest request, IProgress<InstallProgress> progress, CancellationToken ct = default);

    Task<InstallResult> UninstallAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default);

    Task<IReadOnlyList<Package>> GetFeaturedAsync(CancellationToken ct = default);
}

public sealed class InstallRequest
{
    public Package Package { get; set; } = new();
    public bool Silent { get; set; } = true;
    public bool Elevate { get; set; } = true;
    public string? InstallLocation { get; set; }
    public bool IsUpdate { get; set; }
    public string? TargetVersion { get; set; }
    public string? DownloadUrl { get; set; }
    public string? Sha256 { get; set; }
    public InstallerFormat Format { get; set; }
    public IReadOnlyList<string> ExtraArguments { get; set; } = Array.Empty<string>();
}

public sealed record InstallProgress(double Percent, string Stage, string? Detail = null);

public sealed record InstallResult(bool Success, string? Message, string? LogPath = null, string? InstalledVersion = null, bool UserCancelled = false, bool ElevationRequired = false)
{
    public static InstallResult Ok(string? message = null, string? version = null) => new(true, message ?? "Success", null, version);
    public static InstallResult Fail(string message, string? logPath = null) => new(false, message, logPath);
    public static InstallResult FailElevation(string message, string? logPath = null) => new(false, message, logPath, null, false, true);
    public static InstallResult Cancelled() => new(false, "Cancelled", null, null, true);
}

/// <summary>
/// Implemented by sources whose removal command can be retried with a UAC prompt.
/// Used after a non-elevated attempt reports that administrator rights are required.
/// </summary>
public interface IElevatedUninstaller
{
    Task<InstallResult> UninstallElevatedAsync(string packageId, IProgress<InstallProgress> progress, CancellationToken ct = default);
}
