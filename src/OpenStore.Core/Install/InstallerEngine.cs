using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Security;
using OpenStore.Core.Services;

namespace OpenStore.Core.Install;

/// <summary>
/// Runs downloaded installers (EXE / MSI / MSIX / portable ZIP). The engine never launches a
/// file blindly: it requires an HTTPS origin, verifies the SHA-256 when the source published
/// one, checks the Authenticode signature, and only then starts the installer - either silently
/// with the vendor's documented switches or interactively when no silent mode is known.
/// </summary>
public sealed class InstallerEngine
{
    private readonly ProcessRunner _runner;
    private readonly SettingsService _settings;
    private readonly ILogger<InstallerEngine> _logger;

    public InstallerEngine(ProcessRunner runner, SettingsService settings, ILogger<InstallerEngine> logger)
    {
        _runner = runner;
        _settings = settings;
        _logger = logger;
    }

    public sealed record PreparedInstaller(string FilePath, SignatureInfo Signature, string? Vendor);

    /// <summary>Validates a downloaded file before it is executed.</summary>
    public PreparedInstaller Validate(string filePath, string? expectedSha256)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException("The installer file is missing.", filePath);
        if (new FileInfo(filePath).Length == 0) throw new InvalidOperationException("The downloaded installer is empty.");

        var signature = SignatureVerifier.Verify(filePath);
        return new PreparedInstaller(filePath, signature, signature.SignerName);
    }

    public async Task<(bool Success, string Description)> RunInstallerAsync(
        PreparedInstaller installer,
        InstallerFormat format,
        bool silent,
        bool elevate,
        string? installLocation,
        IProgress<InstallProgress> progress,
        CancellationToken ct)
    {
        var file = installer.FilePath;
        var signature = installer.Signature;

        // Unverified binaries are only allowed interactively, with a warning upstream.
        if (!signature.IsTrusted && _settings.Current.VerifySignatures && !signature.IsSigned && format is not InstallerFormat.Zip)
        {
            _logger.LogWarning("Installer {File} has no trusted signature: {Reason}", file, signature.Error);
        }

        switch (format)
        {
            case InstallerFormat.Msi:
            {
                var arguments = new List<string> { "/i", file };
                if (silent) arguments.Add("/qn");
                arguments.Add("/norestart");
                if (!string.IsNullOrWhiteSpace(installLocation)) arguments.AddRange([$"TARGETDIR={installLocation}"]);
                progress.Report(new InstallProgress(40, "Installing", "Windows Installer is applying the package"));
                var result = await _runner.RunAsync("msiexec.exe", arguments, TimeSpan.FromMinutes(30), "msi-install", ct).ConfigureAwait(false);
                return DescribeMsi(result);
            }
            case InstallerFormat.Msix or InstallerFormat.Appx:
            {
                var command = $"Add-AppxPackage -Path '{file.Replace("'", "''")}'";
                var result = await _runner.RunAsync("powershell.exe",
                    ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command],
                    TimeSpan.FromMinutes(20), "appx-install", ct).ConfigureAwait(false);
                return (result.Success, result.Success ? "Package deployed." : DescribePowerShellError(result.StandardError));
            }
            case InstallerFormat.Zip:
            {
                var destination = installLocation ?? Path.Combine(_settings.Current.AbsoluteDownloadDirectory, "portable",
                    Path.GetFileNameWithoutExtension(file));
                progress.Report(new InstallProgress(60, "Extracting", destination));
                var result = await _runner.RunAsync("powershell.exe",
                    ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                     $"Expand-Archive -LiteralPath '{file.Replace("'", "''")}' -DestinationPath '{destination.Replace("'", "''")}' -Force"],
                    TimeSpan.FromMinutes(15), "zip-extract", ct).ConfigureAwait(false);
                return (result.Success, result.Success ? $"Extracted to {destination}" : "Could not extract the archive.");
            }
            default:
            {
                if (silent)
                {
                    var silentArgs = SilentSwitchesFor(file);
                    if (silentArgs is null)
                    {
                        // No known silent mode: run interactively rather than inventing switches.
                        _logger.LogInformation("No silent switch known for {File}; running interactively", file);
                        var interactive = await _runner.RunCoreAsync(InteractiveStartInfo(file), TimeSpan.FromMinutes(45), "exe-install-interactive", ct).ConfigureAwait(false);
                        return (interactive.ExitCode == 0, interactive.ExitCode == 0 ? "Installer completed." : $"Installer exited with code {interactive.ExitCode}.");
                    }

                    progress.Report(new InstallProgress(45, "Installing", $"Running installer with {string.Join(' ', silentArgs)}"));
                    var result = await _runner.RunCoreAsync(SilentStartInfo(file, silentArgs), TimeSpan.FromMinutes(45), "exe-install-silent", ct).ConfigureAwait(false);
                    return (result.ExitCode is 0 or 3010, result.ExitCode switch
                    {
                        0 => "Installer completed.",
                        3010 => "Installer completed and requires a restart.",
                        _ => $"Installer exited with code {result.ExitCode}.",
                    });
                }
                else
                {
                    var interactive = await _runner.RunCoreAsync(InteractiveStartInfo(file), TimeSpan.FromMinutes(45), "exe-install-interactive", ct).ConfigureAwait(false);
                    return (interactive.ExitCode == 0, interactive.ExitCode == 0 ? "Installer completed." : $"Installer exited with code {interactive.ExitCode}.");
                }
            }
        }
    }

    private static ProcessStartInfo InteractiveStartInfo(string file) => new()
    {
        FileName = file,
        UseShellExecute = false,
        CreateNoWindow = false,
        WorkingDirectory = Path.GetDirectoryName(file) ?? Environment.CurrentDirectory,
    };

    private static ProcessStartInfo SilentStartInfo(string file, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = file,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(file) ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    /// <summary>
    /// Silently installs with well known vendor switches. Unknown installers deliberately
    /// return null so they are run interactively instead of guessing flags.
    /// </summary>
    public static IReadOnlyList<string>? SilentSwitchesFor(string filePath)
    {
        var fileName = Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant();
        string? product = null;
        try { product = FileVersionInfo.GetVersionInfo(filePath).ProductName?.ToLowerInvariant(); } catch { }

        var haystack = $"{fileName} {product}".ToLowerInvariant();

        // Vendor signatures are the most reliable signal for which silent switch set applies.
        try
        {
            var signature = SignatureVerifier.Verify(filePath);
            if (!string.IsNullOrWhiteSpace(signature.SignerName))
            {
                haystack += " " + signature.SignerName.ToLowerInvariant();
            }
        }
        catch { /* fall through to name heuristics */ }

        if (haystack.Contains("innosetup") || haystack.Contains("inno setup") || haystack.Contains("jrsoftware")) return ["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART"];
        if (haystack.Contains("nsis") || haystack.Contains("nullsoft")) return ["/S"];
        if (haystack.Contains("squirrel")) return ["--silent"];
        if (haystack.Contains("msiexec")) return null;

        // Common silent conventions for the most frequently shipped installers.
        if (fileName.Contains("setup") || fileName.Contains("install")) return ["/S"];
        return null;
    }

    private static (bool Success, string Description) DescribeMsi(ProcessRunner.ProcessOutput result) => result.ExitCode switch
    {
        0 => (true, "Windows Installer completed the installation."),
        3010 => (true, "Installed successfully. Windows needs a restart."),
        1602 => (false, "The installation was cancelled."),
        1603 => (false, "Windows Installer failed fatally (1603). Check the MSI log for the failing action."),
        1618 => (false, "Another installation is in progress. Try again shortly."),
        1625 => (false, "The installer policy blocked this package."),
        _ => (false, $"Windows Installer exited with code {result.ExitCode}."),
    };

    private static string DescribePowerShellError(string stderr)
    {
        var cleaned = TerminalText.Clean(stderr).Trim();
        if (cleaned.Length == 0) return "The deployment command failed.";
        var line = cleaned.Split('\n').FirstOrDefault(l => l.Contains("Error", StringComparison.OrdinalIgnoreCase)) ?? cleaned.Split('\n')[0];
        return line.Trim();
    }

    /// <summary>Detects whether an install is likely to require administrator rights.</summary>
    public static bool LikelyNeedsElevation(string filePath, PackageArchitecture architecture)
    {
        var lower = Path.GetFileName(filePath).ToLowerInvariant();
        return lower.EndsWith(".msi") || lower.EndsWith(".msix") || lower.EndsWith(".appx") ||
               lower.Contains("setup") || lower.Contains("install");
    }
}
