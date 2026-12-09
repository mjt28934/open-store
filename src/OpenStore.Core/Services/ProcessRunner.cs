using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Models;

namespace OpenStore.Core.Services;

/// <summary>
/// Central place where external executables are started. Arguments are always passed
/// through <see cref="ProcessStartInfo.ArgumentList"/> so package ids can never be
/// interpreted by a shell (no command injection), output is captured to a log file,
/// and every call has a timeout plus cancellation.
/// </summary>
public sealed class ProcessRunner
{
    private readonly ILogger<ProcessRunner> _logger;

    public ProcessRunner(ILogger<ProcessRunner> logger) => _logger = logger;

    public static string LogDirectory => Path.Combine(AppSettings.AppDataDirectory, "logs");

    public sealed record ProcessOutput(int ExitCode, string StandardOutput, string StandardError, bool TimedOut, string LogPath)
    {
        public bool Success => ExitCode == 0 && !TimedOut;
    }

    public Task<ProcessOutput> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        TimeSpan timeout,
        string logName,
        CancellationToken ct = default,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var program = ResolveExecutable(fileName);
        var startInfo = new ProcessStartInfo
        {
            FileName = program,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory ?? AppSettings.AppDataDirectory,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        return RunCoreAsync(startInfo, timeout, logName, ct);
    }

    public async Task<ProcessOutput> RunCoreAsync(ProcessStartInfo startInfo, TimeSpan timeout, string logName, CancellationToken ct)
    {
        Directory.CreateDirectory(LogDirectory);
        var logPath = Path.Combine(LogDirectory, $"{Sanitize(logName)}-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        // A missing optional package manager is normal (Scoop and Chocolatey are not always
        // installed). Report it as data, not as an error, so logs stay useful.
        if (!Path.IsPathRooted(startInfo.FileName) && !File.Exists(startInfo.FileName) && !ExistsOnPath(startInfo.FileName))
        {
            _logger.LogDebug("Executable not installed: {File}", startInfo.FileName);
            return new ProcessOutput(-1, string.Empty, $"'{startInfo.FileName}' is not installed on this PC.", false, logPath);
        }

        // Interactive uninstallers are launched through the shell so their own window appears.
        // Output cannot be redirected in that mode, so only the exit code is collected.
        if (startInfo.UseShellExecute)
        {
            return await RunShellAsync(startInfo, timeout, logName, ct).ConfigureAwait(false);
        }

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new object();

        void AppendListener(string prefix, string data)
        {
            if (string.IsNullOrEmpty(data)) return;
            lock (gate)
            {
                var buffer = prefix == "OUT" ? stdout : stderr;
                buffer.AppendLine(data);
                if (buffer.Length > 2_000_000) buffer.Remove(0, 1_000_000);
            }
        }

        _logger.LogInformation("Starting {File} {Args}", startInfo.FileName,
            string.Join(' ', startInfo.ArgumentList.Select(QuoteForLog)));

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendListener("OUT", e.Data ?? string.Empty);
        process.ErrorDataReceived += (_, e) => AppendListener("ERR", e.Data ?? string.Empty);

        try
        {
            if (!process.Start())
            {
                return new ProcessOutput(-1, string.Empty, "Process failed to start.", false, logPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start {File}", startInfo.FileName);
            return new ProcessOutput(-1, string.Empty, ex.Message, false, logPath);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Close stdin so prompts from a CLI fail fast instead of hanging.
        try { process.StandardInput.Close(); } catch { /* already closed */ }

        var timedOut = false;
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = timeoutCts.IsCancellationRequested;
            TryKill(process);
            _logger.LogWarning("{File} was {Reason}", startInfo.FileName, timedOut ? "timed out" : "cancelled");
        }

        // Ensure async readers have flushed.
        try { process.WaitForExit(5000); } catch { /* ignore */ }

        string outText, errText;
        lock (gate)
        {
            outText = stdout.ToString();
            errText = stderr.ToString();
        }

        var exitCode = timedOut ? -1 : SafeExitCode(process);

        var log = new StringBuilder();
        log.AppendLine($"# {startInfo.FileName} {string.Join(' ', startInfo.ArgumentList.Select(QuoteForLog))}");
        log.AppendLine($"# started {DateTimeOffset.Now:O}  exit={exitCode}  timedout={timedOut}  cancelled={ct.IsCancellationRequested}");
        log.AppendLine("--- stdout ---");
        log.AppendLine(outText);
        log.AppendLine("--- stderr ---");
        log.AppendLine(errText);

        try { await File.WriteAllTextAsync(logPath, log.ToString(), CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Could not write process log {Path}", logPath); }

        return new ProcessOutput(exitCode, outText, errText, timedOut, logPath);
    }

    /// <summary>
    /// Starts a process with UAC elevation through the shell and waits for it to exit.
    /// Output cannot be redirected when elevating, but the exit code is available.
    /// </summary>
    public async Task<ProcessOutput> RunElevatedAsync(string fileName, IEnumerable<string> arguments, TimeSpan timeout, string logName, CancellationToken ct = default)
    {
        var program = ResolveExecutable(fileName);
        var startInfo = new ProcessStartInfo
        {
            FileName = program,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        _logger.LogInformation("Elevated start {File} {Args}", startInfo.FileName,
            string.Join(' ', startInfo.ArgumentList.Select(QuoteForLog)));

        Directory.CreateDirectory(LogDirectory);
        var logPath = Path.Combine(LogDirectory, $"{Sanitize(logName)}-elevated-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED - the user dismissed the UAC prompt.
            return new ProcessOutput(-2, string.Empty, "Elevation was cancelled by the user.", false, logPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Elevated start failed for {File}", fileName);
            return new ProcessOutput(-1, string.Empty, ex.Message, false, logPath);
        }

        if (process is null)
        {
            return new ProcessOutput(-1, string.Empty, "Process failed to start.", false, logPath);
        }

        using (process)
        {
            var timedOut = false;
            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = timeoutCts.IsCancellationRequested;
                TryKill(process);
            }

            var exitCode = timedOut ? -1 : SafeExitCode(process);
            try
            {
                await File.WriteAllTextAsync(logPath,
                    $"# elevated {startInfo.FileName} {string.Join(' ', startInfo.ArgumentList.Select(QuoteForLog))}\n# exit={exitCode} timedout={timedOut}",
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* logging is best-effort */ }

            return new ProcessOutput(exitCode, string.Empty, string.Empty, timedOut, logPath);
        }
    }

    /// <summary>
    /// Runs a process that must open its own UI (shell verb, no redirection) and waits for it.
    /// Only the exit code is available; 1223/740 are reported as cancellation/elevation errors.
    /// </summary>
    private async Task<ProcessOutput> RunShellAsync(ProcessStartInfo startInfo, TimeSpan timeout, string logName, CancellationToken ct)
    {
        var logPath = Path.Combine(LogDirectory, $"{Sanitize(logName)}-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        if (!Path.IsPathRooted(startInfo.FileName) && !File.Exists(startInfo.FileName) && !ExistsOnPath(startInfo.FileName))
        {
            _logger.LogDebug("Executable not installed: {File}", startInfo.FileName);
            return new ProcessOutput(-1, string.Empty, $"'{startInfo.FileName}' is not installed on this PC.", false, logPath);
        }

        _logger.LogInformation("Starting interactive {File} {Args}", startInfo.FileName,
            string.Join(' ', startInfo.ArgumentList.Select(QuoteForLog)));

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new ProcessOutput(-2, string.Empty, "The administrator prompt was cancelled.", false, logPath);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 740)
        {
            return new ProcessOutput(-3, string.Empty, "This uninstaller requires administrator rights.", false, logPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start {File}", startInfo.FileName);
            return new ProcessOutput(-1, string.Empty, ex.Message, false, logPath);
        }

        if (process is null)
        {
            return new ProcessOutput(-1, string.Empty, "Process failed to start.", false, logPath);
        }

        using (process)
        {
            var timedOut = false;
            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = timeoutCts.IsCancellationRequested;
                TryKill(process);
            }

            var exitCode = timedOut ? -1 : SafeExitCode(process);
            try
            {
                await File.WriteAllTextAsync(logPath,
                    $"# shell {startInfo.FileName} {string.Join(' ', startInfo.ArgumentList.Select(QuoteForLog))}\n" +
                    $"# exit={exitCode} timedout={timedOut} cancelled={ct.IsCancellationRequested}",
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* logging is best-effort */ }

            return new ProcessOutput(exitCode, string.Empty, string.Empty, timedOut, logPath);
        }
    }

    /// <summary>Runs a fully built start info (used for registry uninstallers).</summary>
    public async Task<ProcessOutput> RunProcessAsync(ProcessStartInfo startInfo, TimeSpan timeout, string logName, CancellationToken ct = default) =>
        await RunCoreAsync(startInfo, timeout, logName, ct).ConfigureAwait(false);

    /// <summary>Builds a Windows command line for APIs that only accept a single string.</summary>
    public static string BuildCommandLine(string executable, IEnumerable<string> arguments)
    {
        var sb = new StringBuilder(QuoteForLog(executable));
        foreach (var argument in arguments)
        {
            sb.Append(' ').Append(QuoteForLog(argument));
        }
        return sb.ToString();
    }

    public static string QuoteForLog(string value) =>
        value.Length > 0 && value.All(c => !char.IsWhiteSpace(c) && c != '"')
            ? value
            : '"' + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + '"';

    /// <summary>Finds an executable on PATH or in a known package manager location.</summary>
    public static string ResolveExecutable(string fileName)
    {        if (Path.IsPathRooted(fileName) && File.Exists(fileName)) return fileName;

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* invalid PATH entry */ }
        }

        foreach (var candidate in KnownLocations(fileName))
        {
            if (File.Exists(candidate)) return candidate;
        }

        return fileName;
    }

    /// <summary>True when the file exists on PATH (used to distinguish "not installed").</summary>
    private static bool ExistsOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(directory.Trim(), fileName))) return true;
            }
            catch { }
        }
        return false;
    }

    private static IEnumerable<string> KnownLocations(string fileName)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return fileName.ToLowerInvariant() switch
        {
            "winget.exe" => [Path.Combine(localAppData, "Microsoft", "WindowsApps", "winget.exe")],
            "choco.exe" => [Path.Combine(programFiles, "Chocolatey", "bin", "choco.exe")],
            "scoop.cmd" or "scoop" => [Path.Combine(userProfile, "scoop", "shims", "scoop.cmd")],
            "gh.exe" => [Path.Combine(programFiles, "GitHub CLI", "gh.exe")],
            _ => Array.Empty<string>(),
        };
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; } catch { return -1; }
    }

    private void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Kill failed");
        }
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '-' : c).ToArray());
        return cleaned.Length > 60 ? cleaned[..60] : cleaned;
    }
}
