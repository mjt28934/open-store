using Microsoft.Extensions.DependencyInjection;
using OpenStore.Core;
using OpenStore.Core.Inventory;
using OpenStore.Core.Models;

namespace OpenStore.Diagnostics;

/// <summary>Ad-hoc inspection helper: dotnet run --project tools/OpenStore.Diagnostics -- dupes</summary>
public static class DuplicateReport
{
    public static async Task RunAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging(_ => { });
        services.AddOpenStoreCore();
        await using var provider = services.BuildServiceProvider();
        var scanner = provider.GetRequiredService<InstalledAppScanner>();
        var apps = await scanner.ScanAsync(true);

        Console.WriteLine($"{apps.Count} apps after merge");
        foreach (var group in apps.GroupBy(a => a.Name.ToLowerInvariant()).Where(g => g.Count() > 1).Take(15))
        {
            Console.WriteLine(string.Join("   |   ", group.Select(a => $"{a.Source}:{a.PackageId ?? a.ProductCode ?? a.Id}")));
        }

        Console.WriteLine("--- winget rows ---");
        foreach (var app in apps.Where(a => a.Source is InstalledSourceKind.WinGet or InstalledSourceKind.MicrosoftStore).Take(20))
        {
            Console.WriteLine($"{app.Source,-16} {app.Name,-40} {app.PackageId}");
        }
    }
}
