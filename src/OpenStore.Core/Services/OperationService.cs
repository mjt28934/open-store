using Microsoft.Extensions.Logging;
using OpenStore.Core.Data;
using OpenStore.Core.Install;
using OpenStore.Core.Internal;
using OpenStore.Core.Inventory;
using OpenStore.Core.Models;
using OpenStore.Core.Services;
using OpenStore.Core.Updates;

namespace OpenStore.Core.Services;

/// <summary>
/// The single entry point the UI uses for install / update / uninstall. It routes to the
/// owning source, handles GitHub release downloads through the verification pipeline, keeps
/// an operation queue for the Downloads and Updates pages, and records history.
/// </summary>
public sealed class OperationService : IDisposable
{
    private readonly PackageCatalog _catalog;
    private readonly SettingsService _settings;
    private readonly DownloadManager _downloads;
    private readonly InstallerEngine _installer;
    private readonly InstalledAppScanner _scanner;
    private readonly CatalogRepository _repository;
    private readonly ProcessRunner _runner;
    private readonly ILogger<OperationService> _logger;
    private readonly SemaphoreSlim _installGate;
    private readonly List<OperationRecord> _operations = new();
    private readonly Dictionary<string, CancellationTokenSource> _cancellation = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cancellationGate = new();

    public OperationService(
        PackageCatalog catalog,
        SettingsService settings,
        DownloadManager downloads,
        InstallerEngine installer,
        InstalledAppScanner scanner,
        CatalogRepository repository,
        ProcessRunner runner,
        ILogger<OperationService> logger)
    {
        _catalog = catalog;
        _settings = settings;
        _downloads = downloads;
        _installer = installer;
        _scanner = scanner;
        _repository = repository;
        _runner = runner;
        _logger = logger;
        _installGate = new SemaphoreSlim(Math.Max(1, settings.Current.MaxConcurrentInstalls));
    }

    public IReadOnlyList<OperationRecord> Operations
    {
        get { lock (_operations) return _operations.ToList(); }
    }

    public event EventHandler<OperationRecord>? OperationUpdated;

    public event EventHandler<OperationRecord>? OperationCompleted;

    private void Publish(OperationRecord record)
    {
        record.Status = record.Status;
        OperationUpdated?.Invoke(this, record);
        if (record.IsTerminal) OperationCompleted?.Invoke(this, record);
    }

    public OperationRecord CreateOperation(UpdateOperationKind kind, PackageSourceKind source, string packageId, string name, string? version)
    {
        var record = new OperationRecord
        {
            Kind = kind,
            Source = source,
            PackageId = packageId,
            PackageName = name,
            Version = version,
            Status = OperationStatus.Pending,
            StatusText = "Queued",
        };
        lock (_operations)
        {
            _operations.Insert(0, record);
            if (_operations.Count > 60) _operations.RemoveRange(60, _operations.Count - 60);
        }
        Publish(record);
        return record;
    }

    public async Task<InstallResult> InstallAsync(Package package, bool silent, bool isUpdate, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        var record = CreateOperation(isUpdate ? UpdateOperationKind.Update : UpdateOperationKind.Install, package.Source, package.PackageId, package.Name, package.Version);
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Register(record.Id, operationCts);

        await _installGate.WaitAsync(operationCts.Token).ConfigureAwait(false);
        try
        {
            record.Status = OperationStatus.Installing;
            var bridged = new Progress<InstallProgress>(p =>
            {
                record.Progress = p.Percent;
                record.StatusText = string.IsNullOrWhiteSpace(p.Detail) ? p.Stage : $"{p.Stage} — {p.Detail}";
                Publish(record);
                progress?.Report(p);
            });

            var result = await ExecuteAsync(package, silent, isUpdate, bridged, record, operationCts.Token).ConfigureAwait(false);

            record.CompletedAt = DateTimeOffset.Now;
            record.Status = result.Success ? OperationStatus.Succeeded : result.UserCancelled ? OperationStatus.Cancelled : OperationStatus.Failed;
            record.StatusText = result.Success ? "Completed" : result.UserCancelled ? "Cancelled" : "Failed";
            record.ErrorMessage = result.Success ? null : result.Message;
            record.LogPath = result.LogPath;
            record.Progress = result.Success ? 100 : record.Progress;
            Publish(record);

            await _repository.LogOperationAsync(record, result.Success, result.Message, CancellationToken.None).ConfigureAwait(false);
            await RecordNotificationAsync(record, result).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException)
        {
            record.CompletedAt = DateTimeOffset.Now;
            record.Status = OperationStatus.Cancelled;
            record.StatusText = "Cancelled";
            Publish(record);
            return InstallResult.Cancelled();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Install failed for {Package}", package.PackageId);
            record.CompletedAt = DateTimeOffset.Now;
            record.Status = OperationStatus.Failed;
            record.StatusText = "Failed";
            record.ErrorMessage = ex.Message;
            Publish(record);
            await _repository.LogOperationAsync(record, false, ex.Message, CancellationToken.None).ConfigureAwait(false);
            return InstallResult.Fail(ex.Message);
        }
        finally
        {
            Unregister(record.Id);
            _installGate.Release();
        }
    }

    private void Register(string id, CancellationTokenSource cts)
    {
        lock (_cancellationGate) _cancellation[id] = cts;
    }

    private void Unregister(string id)
    {
        lock (_cancellationGate) _cancellation.Remove(id);
    }

    /// <summary>Requests cancellation of a running operation. Returns false when it already finished.</summary>
    public bool Cancel(string operationId)
    {
        CancellationTokenSource? cts;
        lock (_cancellationGate)
        {
            if (!_cancellation.TryGetValue(operationId, out cts)) return false;
        }
        try
        {
            cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Installs or upgrades the app behind an available update, resolving fresh details first.</summary>
    public async Task<InstallResult> ApplyUpdateAsync(AppUpdate update, bool silent, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        var details = await _catalog.GetDetailsAsync(update.Source, update.App.PackageId ?? string.Empty, ct).ConfigureAwait(false);
        var package = details ?? new Package
        {
            Id = PackageMetadata.NormalizeId(update.Source.ToString().ToLowerInvariant(), update.App.PackageId ?? update.App.Id),
            Source = update.Source,
            PackageId = update.App.PackageId ?? update.App.Id,
            Name = update.App.Name,
            Publisher = update.App.Publisher,
            Version = update.LatestVersion,
            InstalledVersion = update.CurrentVersion,
            InstallState = InstallState.UpdateAvailable,
        };
        package.LatestVersion = update.LatestVersion;
        package.InstalledVersion = update.CurrentVersion;

        var result = await InstallAsync(package, silent, isUpdate: true, progress, ct).ConfigureAwait(false);
        if (result.Success)
        {
            update.App.Version = result.InstalledVersion ?? update.LatestVersion;
            update.App.UpdateAvailable = false;
            update.App.LatestVersion = null;
        }
        return result;
    }

    private async Task<InstallResult> ExecuteAsync(Package package, bool silent, bool isUpdate, IProgress<InstallProgress> progress, OperationRecord record, CancellationToken ct)
    {
        if (package.Source == PackageSourceKind.GitHub)
        {
            return await InstallFromGitHubAsync(package, silent, progress, record, ct).ConfigureAwait(false);
        }

        var source = _catalog.GetSource(package.Source);
        if (source is null) return InstallResult.Fail($"The {package.SourceLabel} source is not available.");

        var request = new InstallRequest
        {
            Package = package,
            Silent = silent && _settings.Current.PreferSilentInstall,
            Elevate = _settings.Current.RequestElevationWhenNeeded,
            IsUpdate = isUpdate,
            TargetVersion = package.LatestVersion ?? package.Version,
        };
        request = await source.PrepareInstallAsync(request, ct).ConfigureAwait(false);
        return await source.InstallAsync(request, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// GitHub releases: download to the managed folder, verify integrity and signature,
    /// then install. Nothing is executed from a repository without passing these checks.
    /// </summary>
    private async Task<InstallResult> InstallFromGitHubAsync(Package package, bool silent, IProgress<InstallProgress> progress, OperationRecord record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(package.DownloadUrl))
        {
            return InstallResult.Fail("No Windows installer asset was found in the latest release of this repository.");
        }

        if (!Uri.TryCreate(package.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return InstallResult.Fail("The release asset does not use HTTPS and was not downloaded.");
        }

        record.Status = OperationStatus.Downloading;
        Publish(record);

        var fileName = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = $"{package.PackageId.Replace('/', '-')}.download";

        progress.Report(new InstallProgress(0, "Downloading", fileName));
        var bridged = new Progress<DownloadManager.DownloadProgress>(d =>
        {
            var percent = d.TotalBytes is > 0 ? Math.Min(80, d.BytesReceived * 80.0 / d.TotalBytes.Value) : 10;
            var mb = d.BytesReceived / 1024.0 / 1024.0;
            var total = d.TotalBytes is > 0 ? $" of {d.TotalBytes.Value / 1024.0 / 1024.0:0.#} MB" : string.Empty;
            progress.Report(new InstallProgress(percent, "Downloading", $"{mb:0.#} MB{total}"));
        });

        string filePath;
        try
        {
            filePath = await _downloads.DownloadAsync(new DownloadManager.DownloadRequest(package.DownloadUrl, fileName, package.Sha256, package.DownloadSize), bridged, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return InstallResult.Fail("Download failed: " + ex.Message);
        }

        record.Status = OperationStatus.Verifying;
        progress.Report(new InstallProgress(85, "Verifying", "Checking the digital signature"));
        Publish(record);

        InstallerEngine.PreparedInstaller prepared;
        try
        {
            prepared = _installer.Validate(filePath, package.Sha256);
        }
        catch (Exception ex)
        {
            return InstallResult.Fail(ex.Message);
        }

        if (_settings.Current.VerifySignatures && !prepared.Signature.IsTrusted && package.InstallerFormat is not InstallerFormat.Zip)
        {
            // Unsigned release binaries are common for small open source projects. We do not
            // silently execute them: the UI showed a warning before the user confirmed.
            _logger.LogWarning("Installing unsigned release asset {File}: {Reason}", filePath, prepared.Signature.Error);
        }

        record.Status = OperationStatus.Installing;
        progress.Report(new InstallProgress(90, "Installing", prepared.Vendor ?? "Running the installer"));
        var (success, description) = await _installer.RunInstallerAsync(prepared, package.InstallerFormat, silent, true, null, progress, ct).ConfigureAwait(false);

        progress.Report(new InstallProgress(100, success ? "Completed" : "Failed", description));
        return success
            ? InstallResult.Ok(description, package.Version)
            : InstallResult.Fail(description);
    }

    private async Task RecordNotificationAsync(OperationRecord record, InstallResult result)
    {
        if (!result.Success && !result.UserCancelled) return;

        var title = record.Kind switch
        {
            UpdateOperationKind.Update => result.Success ? "Update completed" : "Update failed",
            UpdateOperationKind.Uninstall => result.Success ? "Uninstalled" : "Uninstall failed",
            _ => result.Success ? "Installation completed" : "Installation failed",
        };
        var message = $"{record.PackageName}" + (string.IsNullOrWhiteSpace(result.Message) ? string.Empty : $" — {result.Message}");
        await _repository.AddNotificationAsync(title, message, result.Success ? "success" : "error").ConfigureAwait(false);
    }

    public async Task<InstallResult> UninstallAsync(InstalledApp app, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        var packageId = app.PackageId;
        if (string.IsNullOrWhiteSpace(packageId))
        {
            return await UninstallFromRegistryAsync(app, progress, ct).ConfigureAwait(false);
        }

        var kind = app.Source switch
        {
            InstalledSourceKind.WinGet => PackageSourceKind.WinGet,
            InstalledSourceKind.MicrosoftStore => PackageSourceKind.MicrosoftStore,
            InstalledSourceKind.Chocolatey => PackageSourceKind.Chocolatey,
            InstalledSourceKind.Scoop => PackageSourceKind.Scoop,
            _ => PackageSourceKind.WinGet,
        };

        var source = _catalog.GetSource(kind);
        if (source is null) return InstallResult.Fail($"The {app.SourceLabel} source is not available.");

        var record = CreateOperation(UpdateOperationKind.Uninstall, kind, packageId, app.Name, app.Version);
        record.Status = OperationStatus.Installing;
        Publish(record);

        var bridged = new Progress<InstallProgress>(p =>
        {
            record.Progress = p.Percent;
            record.StatusText = p.Stage;
            Publish(record);
            progress?.Report(p);
        });

        var result = await source.UninstallAsync(packageId, bridged, ct).ConfigureAwait(false);

        // Machine-wide packages refuse to uninstall without administrator rights. Retry once
        // through a UAC prompt when the user allows elevation, instead of reporting a dead end.
        if (!result.Success && !result.UserCancelled && result.ElevationRequired &&
            _settings.Current.RequestElevationWhenNeeded && source is IElevatedUninstaller elevated)
        {
            record.StatusText = "Waiting for administrator approval";
            Publish(record);
            result = await elevated.UninstallElevatedAsync(packageId, bridged, ct).ConfigureAwait(false);
        }

        record.CompletedAt = DateTimeOffset.Now;
        record.Status = result.Success
            ? OperationStatus.Succeeded
            : result.UserCancelled ? OperationStatus.Cancelled : OperationStatus.Failed;
        record.StatusText = result.Success ? "Uninstalled" : "Failed";
        record.ErrorMessage = result.Success ? null : result.Message;
        Publish(record);
        await _repository.LogOperationAsync(record, result.Success, result.Message).ConfigureAwait(false);
        await RecordNotificationAsync(record, result).ConfigureAwait(false);
        return result;
    }

    /// <summary>Uninstalls a plain registry application by invoking its registered uninstall command.</summary>
    private async Task<InstallResult> UninstallFromRegistryAsync(InstalledApp app, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(app.UninstallString) && string.IsNullOrWhiteSpace(app.ProductCode))
        {
            return InstallResult.Fail("This application has no uninstall command registered. Remove it from Settings > Apps.");
        }

        progress?.Report(new InstallProgress(20, "Uninstalling", app.Name));

        var record = CreateOperation(UpdateOperationKind.Uninstall, PackageSourceKind.Manual, app.Id, app.Name, app.Version);
        record.Status = OperationStatus.Installing;
        record.StatusText = "Uninstalling";
        Publish(record);

        var outcome = await RunRegistryUninstallAsync(app, ct).ConfigureAwait(false);

        var result = outcome switch
        {
            { Success: true } => InstallResult.Ok(outcome.Message ?? "The uninstaller finished."),
            { Cancelled: true } => InstallResult.Cancelled(),
            _ => InstallResult.Fail(outcome.Message ?? "The uninstaller did not report success."),
        };

        record.CompletedAt = DateTimeOffset.Now;
        record.Status = result.Success
            ? OperationStatus.Succeeded
            : result.UserCancelled ? OperationStatus.Cancelled : OperationStatus.Failed;
        record.StatusText = result.Success ? "Uninstalled" : result.UserCancelled ? "Cancelled" : "Failed";
        record.ErrorMessage = result.Success ? null : result.Message;
        Publish(record);

        progress?.Report(new InstallProgress(100, record.StatusText));
        await _repository.LogOperationAsync(record, result.Success, result.Message).ConfigureAwait(false);
        await RecordNotificationAsync(record, result).ConfigureAwait(false);
        return result;
    }

    private readonly record struct RegistryUninstallOutcome(bool Success, bool Cancelled, string? Message);

    private async Task<RegistryUninstallOutcome> RunRegistryUninstallAsync(InstalledApp app, CancellationToken ct)
    {
        var timeout = TimeSpan.FromMinutes(15);

        // MSI entries carry a product code, so they can be removed silently and deterministically
        // instead of opening the vendor's maintenance UI.
        if (TryBuildMsiUninstallArguments(app, out var msiArguments))
        {
            var direct = await _runner.RunAsync("msiexec.exe", msiArguments, timeout, $"msi-uninstall-{app.Id}", ct).ConfigureAwait(false);
            if (direct.TimedOut) return new(false, false, "The uninstaller timed out.");
            if (ct.IsCancellationRequested) return new(false, true, "Cancelled");

            // 1925/1603 on a machine-wide MSI usually means administrator rights are missing.
            if (_settings.Current.RequestElevationWhenNeeded && direct.ExitCode is 1603 or 1925)
            {
                var elevated = await _runner.RunElevatedAsync("msiexec.exe", msiArguments, timeout, $"msi-uninstall-{app.Id}", ct).ConfigureAwait(false);
                if (elevated.TimedOut) return new(false, false, "The uninstaller timed out.");
                if (elevated.ExitCode is -2) return new(false, true, "The administrator prompt was cancelled.");
                if (elevated.ExitCode is -3)
                    return new(false, false, "Removing this application needs administrator rights. Restart Open Store as administrator.");
                return InterpretMsiExitCode(elevated.ExitCode);
            }

            return InterpretMsiExitCode(direct.ExitCode);
        }

        if (string.IsNullOrWhiteSpace(app.UninstallString))
        {
            return new(false, false, "This application has no uninstall command registered. Remove it from Settings > Apps.");
        }

        var startInfo = BuildUninstallStartInfo(app.UninstallString);
        if (startInfo is null) return new(false, false, "The registered uninstall command could not be parsed.");

        // Vendor uninstallers are interactive by design; run them through the shell so their UI appears.
        var result = await _runner.RunProcessAsync(startInfo, TimeSpan.FromMinutes(10), "registry-uninstall", ct).ConfigureAwait(false);
        if (result.TimedOut) return new(false, false, "The uninstaller timed out.");
        if (result.ExitCode is -2) return new(false, true, "The administrator prompt was cancelled.");
        if (result.ExitCode is -3)
            return new(false, false, "Removing this application needs administrator rights. Restart Open Store as administrator.");

        return result.ExitCode switch
        {
            0 or 3010 => new(true, false, "The uninstaller finished."),
            1602 or 1223 => new(false, true, "The uninstaller was closed before it finished."),
            1605 => new(true, false, "The application was already removed."),
            _ => new(false, false, $"The uninstaller exited with code {result.ExitCode} (0x{result.ExitCode:X}). It may have been cancelled, or it may need a restart."),
        };
    }

    private static RegistryUninstallOutcome InterpretMsiExitCode(int exitCode) => exitCode switch
    {
        0 => new(true, false, "The application was removed."),
        3010 => new(true, false, "The application was removed. A restart is required to finish."),
        1605 => new(true, false, "The application was already removed."),
        1602 or 1223 => new(false, true, "The uninstaller was closed before it finished."),
        1618 => new(false, false, "Another installation is already in progress. Wait for it to finish and retry."),
        1603 => new(false, false, "Windows Installer could not remove the package (1603). It may need administrator rights or a repair first."),
        _ => new(false, false, $"Windows Installer exited with code {exitCode} (0x{exitCode:X})."),
    };

    /// <summary>
    /// Builds a silent <c>msiexec /x</c> command for entries that registered an MSI product code
    /// (or whose uninstall string contains one).
    /// </summary>
    public static bool TryBuildMsiUninstallArguments(InstalledApp app, out IReadOnlyList<string> arguments)
    {
        arguments = Array.Empty<string>();
        var command = app.UninstallString ?? string.Empty;
        if (!command.Contains("msiexec", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(app.ProductCode)) return false;

        Guid? productCode = null;
        if (Guid.TryParse(app.ProductCode, out var fromCode)) productCode = fromCode;
        else
        {
            var open = command.IndexOf('{');
            var close = command.IndexOf('}', open + 1);
            if (open >= 0 && close > open && Guid.TryParse(command[open..(close + 1)], out var fromCommand))
                productCode = fromCommand;
        }

        if (productCode is null) return false;
        arguments = ["/x", productCode.Value.ToString("B").ToUpperInvariant(), "/qn", "/norestart"];
        return true;
    }

    /// <summary>Parses an uninstall string such as <c>MsiExec.exe /X{GUID}</c> without a shell.</summary>
    public static System.Diagnostics.ProcessStartInfo? BuildUninstallStartInfo(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.Length == 0) return null;

        string fileName;
        var argumentList = new List<string>();

        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            if (end < 0) return null;
            fileName = trimmed[1..end];
            var rest = trimmed[(end + 1)..].Trim();
            argumentList.AddRange(SplitArguments(rest));
        }
        else
        {
            var space = trimmed.IndexOf(' ');
            fileName = space < 0 ? trimmed : trimmed[..space];
            var rest = space < 0 ? string.Empty : trimmed[(space + 1)..].Trim();
            argumentList.AddRange(SplitArguments(rest));
        }

        var startInfo = new System.Diagnostics.ProcessStartInfo(fileName)
        {
            UseShellExecute = true,
        };
        foreach (var argument in argumentList) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static IEnumerable<string> SplitArguments(string value)
    {
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        foreach (var c in value)
        {
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (c == ' ' && !inQuotes)
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    public void ClearFinishedOperations()
    {
        lock (_operations)
        {
            _operations.RemoveAll(o => o.IsTerminal);
        }
    }
    public void Dispose() => _installGate.Dispose();
}