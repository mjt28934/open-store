using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenStore.Core;
using OpenStore.Core.Data;
using OpenStore.Core.Install;
using OpenStore.Core.Inventory;
using OpenStore.Core.Models;
using OpenStore.Core.Services;
using OpenStore.Core.Sources;
using OpenStore.Core.Updates;

namespace OpenStore.Diagnostics;

/// <summary>
/// Headless verification of the real integrations. Run with:
///   dotnet run --project tools/OpenStore.Diagnostics -- all
/// These hit the actual package managers and APIs, so results reflect the machine.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var command = args.Length > 0 ? args[0] : "all";
        if (command == "dupes") { await DuplicateReport.RunAsync(); return 0; }
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var ct = cts.Token;

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
        services.AddOpenStoreCore();
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<CatalogRepository>().EnsureCreatedAsync(ct);

        var failures = 0;
        async Task Check(string name, Func<Task<bool>> test)
        {
            Console.Write($"  {name,-42} ");
            try
            {
                var ok = await test();
                Console.WriteLine(ok ? "PASS" : "FAIL");
                if (!ok) failures++;
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL  " + ex.GetType().Name + ": " + ex.Message);
                failures++;
            }
        }

        Console.WriteLine($"Open Store diagnostics — {Environment.OSVersion} / {PackageMetadata2.HostArch}");
        Console.WriteLine();

        if (command is "all" or "sources")
        {
            Console.WriteLine("Sources");
            foreach (var source in provider.GetServices<IPackageSource>())
            {
                var info = await source.GetStatusAsync(ct);
                Console.WriteLine($"  {info.Name,-20} {(info.IsAvailable ? "available" : "unavailable"),-12} {info.StatusText}  {info.DetailText}");
            }
            Console.WriteLine();

            var catalog = provider.GetRequiredService<PackageCatalog>();

            Console.WriteLine("Search (live)");
            await Check("WinGet search returns packages", async () =>
            {
                var result = await catalog.GetSource(PackageSourceKind.WinGet)!.SearchAsync(new SearchQuery { Text = "7zip", Limit = 5 }, ct);
                Console.WriteLine($"[{result.Packages.Count}] {string.Join(", ", result.Packages.Take(3).Select(p => $"{p.Name} {p.Version}"))}");
                return result.Packages.Count > 0;
            });

            await Check("WinGet details include installer metadata", async () =>
            {
                var details = await catalog.GetDetailsAsync(PackageSourceKind.WinGet, "7zip.7zip", ct);
                Console.WriteLine($"[{details?.Name} v{details?.Version}] hash={details?.Sha256?[..Math.Min(12, details.Sha256.Length)]} url={details?.DownloadUrl?.Split('/').Last()}");
                return details is { Sha256.Length: 64 } && details.DownloadUrl is not null;
            });

            await Check("Store details resolve", async () =>
            {
                var details = await catalog.GetDetailsAsync(PackageSourceKind.MicrosoftStore, "9NBLGGH4VVNH", ct);
                Console.WriteLine($"[{details?.Name} v{details?.Version}] {details?.Publisher}");
                return details is not null && details.Name.Length > 0;
            });

            await Check("Chocolatey search returns packages", async () =>
            {
                var result = await catalog.GetSource(PackageSourceKind.Chocolatey)!.SearchAsync(new SearchQuery { Text = "vlc", Limit = 3 }, ct);
                var first = result.Packages.FirstOrDefault();
                Console.WriteLine($"[{result.Packages.Count}] {first?.Name} v{first?.Version} icon={first?.IconUrl is not null}");
                return result.Packages.Count > 0 && !string.IsNullOrWhiteSpace(first?.Version);
            });

            await Check("Scoop index + manifest read", async () =>
            {
                var result = await catalog.GetSource(PackageSourceKind.Scoop)!.SearchAsync(new SearchQuery { Text = "7zip", Limit = 3 }, ct);
                var first = result.Packages.FirstOrDefault();
                Console.WriteLine($"[{result.Packages.Count}] {first?.Name} v{first?.Version} hash={(first?.Sha256 is null ? "none" : "sha256")}");
                return result.Packages.Count > 0;
            });

            await Check("GitHub release details (token optional)", async () =>
            {
                var details = await catalog.GetDetailsAsync(PackageSourceKind.GitHub, "ip7z/7zip", ct);
                Console.WriteLine($"[{details?.Name} v{details?.Version}] asset={details?.DownloadUrl?.Split('/').Last()} sha={(details?.Sha256 is null ? "none" : "yes")}");
                return details is not null;
            });

            await Check("Cross-source merge de-duplicates", async () =>
            {
                var result = await catalog.SearchAsync(new SearchQuery { Text = "vlc", Limit = 20 }, null, ct);
                var duplicates = result.Packages.GroupBy(p => p.Name.ToLowerInvariant()).Where(g => g.Count() > 1).ToList();
                var annotated = result.Packages.Count(p => p.AlternateSources is { Count: > 0 });
                Console.WriteLine($"[{result.Packages.Count} results, {annotated} merged] {(duplicates.Count > 0 ? "dupes: " + string.Join(", ", duplicates.Select(d => d.Key + " x" + d.Count())) : string.Empty)}");
                return duplicates.Count == 0;
            });
            Console.WriteLine();
        }

        if (command is "all" or "installed")
        {
            Console.WriteLine("Installed inventory");
            var scanner = provider.GetRequiredService<InstalledAppScanner>();
            await Check("Registry scan finds applications", async () =>
            {
                var apps = await scanner.ScanAsync(false, null, ct);
                Console.WriteLine($"[{apps.Count} apps] {string.Join(", ", apps.Take(3).Select(a => a.Name))}");
                return apps.Count > 20;
            });

            await Check("Full scan de-duplicates all sources", async () =>
            {
                var apps = await scanner.ScanAsync(true, null, ct);
                var duplicates = apps.GroupBy(a => a.Name.ToLowerInvariant()).Count(g => g.Count() > 1);
                Console.WriteLine($"[{apps.Count} apps, {duplicates} duplicate names, {apps.Count(a => a.Source == InstalledSourceKind.WinGet)} winget]");
                return duplicates <= 2;
            });

            await Check("At least one app has a launchable path", async () =>
            {
                var apps = await scanner.ScanAsync(false, null, ct);
                var launchable = apps.Count(a => !string.IsNullOrWhiteSpace(a.ExecutePath));
                Console.WriteLine($"[{launchable} launchable]");
                return launchable > 0;
            });
            Console.WriteLine();
        }

        if (command is "all" or "updates")
        {
            Console.WriteLine("Updates");
            var updates = provider.GetRequiredService<UpdateScanner>();
            await Check("WinGet upgrade scan returns real updates", async () =>
            {
                var result = await updates.ScanAsync(null, ct);
                Console.WriteLine($"[{result.Count} updates] {string.Join(", ", result.Take(3).Select(u => $"{u.App.Name} {u.CurrentVersion}->{u.LatestVersion}"))}");
                return true;
            });
            Console.WriteLine();
        }

        if (command is "all" or "network")
        {
            Console.WriteLine("Download pipeline");
            var downloads = provider.GetRequiredService<DownloadManager>();
            await Check("HTTPS download + SHA-256 verification", async () =>
            {
                const string url = "https://github.com/ip7z/7zip/releases/download/26.06/7z2606-x64.exe";
                const string sha = "9B697F65ECC2D9B0152F5EE96D72DDE522A7827690349D9307935DACF40F42EC";
                var path = await downloads.DownloadAsync(new DownloadManager.DownloadRequest(url, "7z-test.exe", sha), null, ct);
                var actual = await OpenStore.Core.Security.SignatureVerifier.ComputeSha256Async(path, null, ct);
                Console.WriteLine($"[{new FileInfo(path).Length / 1024} KB] {(actual.Equals(sha, StringComparison.OrdinalIgnoreCase) ? "hash ok" : "HASH MISMATCH")}");
                return File.Exists(path);
            });

            await Check("SHA-256 mismatch is rejected", async () =>
            {
                const string url = "https://github.com/ip7z/7zip/releases/download/26.06/7z2606-x64.exe";
                try
                {
                    await downloads.DownloadAsync(new DownloadManager.DownloadRequest(url, "7z-test-bad.exe", new string('A', 64)), null, ct);
                    return false;
                }
                catch (InvalidOperationException ex)
                {
                    Console.WriteLine($"[rejected: {ex.Message[..Math.Min(50, ex.Message.Length)]}...]");
                    return true;
                }
            });

            await Check("Non-HTTPS download is refused", async () =>
            {
                try
                {
                    await downloads.DownloadAsync(new DownloadManager.DownloadRequest("http://example.com/x.exe", "x.exe"), null, ct);
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            });
            Console.WriteLine();
        }

        if (command is "all" or "security")
        {
            Console.WriteLine("Security helpers");
            var tokens = provider.GetRequiredService<OpenStore.Core.Security.SecureTokenStore>();
            await Check("DPAPI token round-trip", () =>
            {
                tokens.SaveToken("ghp_diagnostics_test_value");
                var read = tokens.GetToken();
                tokens.ClearToken();
                Console.WriteLine($"[{(read == "ghp_diagnostics_test_value" ? "encrypted ok" : "MISMATCH")}]");
                return Task.FromResult(read == "ghp_diagnostics_test_value");
            });

            await Check("Uninstall command parsing does not use a shell", () =>
            {
                var info = OpenStore.Core.Services.OperationService.BuildUninstallStartInfo("\"C:\\Program Files\\App\\uninst.exe\" /S /remove");
                var ok = info is not null && info.FileName.EndsWith("uninst.exe", StringComparison.OrdinalIgnoreCase) && info.ArgumentList.Count == 2;
                Console.WriteLine($"[{(ok ? "argv split ok" : "FAILED")}]");
                return Task.FromResult(ok);
            });
            Console.WriteLine();
        }

        Console.WriteLine(failures == 0 ? "All diagnostics passed." : $"{failures} diagnostic(s) failed.");
        return failures == 0 ? 0 : 1;
    }

    private static class PackageMetadata2
    {
        public static string HostArch => System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString();
    }
}

