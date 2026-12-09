using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Data;
using OpenStore.Core.Install;
using OpenStore.Core.Inventory;
using OpenStore.Core.Models;
using OpenStore.Core.Security;
using OpenStore.Core.Services;
using OpenStore.Core.Sources;
using OpenStore.Core.Updates;

namespace OpenStore.Core;

/// <summary>Registers the whole application layer. Shared by the app and the headless test harness.</summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddOpenStoreCore(this IServiceCollection services)
    {
        services.AddLogging(builder => builder.AddProvider(new FileLoggerProvider(Path.Combine(AppSettings.AppDataDirectory, "logs"))));

        services.AddDbContextFactory<StoreDbContext>(options =>
            options.UseSqlite($"Data Source={Path.Combine(AppSettings.AppDataDirectory, "openstore.db")}"));

        services.AddHttpClient("api", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenStore/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            AllowAutoRedirect = true,
        });

        services.AddHttpClient("github", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenStore/1.0");
        });

        services.AddHttpClient("github-cdn", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenStore/1.0");
        });

        services.AddHttpClient("download", client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenStore/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            AllowAutoRedirect = true,
        });

        services.AddHttpClient("icons", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenStore/1.0");
        });

        services.AddSingleton<ProcessRunner>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<SecureTokenStore>();
        services.AddSingleton<CatalogRepository>();
        services.AddSingleton<IconService>();
        services.AddSingleton<AppIconExtractor>();
        services.AddSingleton<InstalledAppScanner>();
        services.AddSingleton<UpdateScanner>();
        services.AddSingleton<PackageCatalog>();
        services.AddSingleton<ShelfCache>();
        services.AddSingleton<DownloadManager>();
        services.AddSingleton<InstallerEngine>();
        services.AddSingleton<OperationService>();
        services.AddSingleton<IToastPublisher, NullToastPublisher>();
        services.AddSingleton<NotificationService>();

        services.AddSingleton<IPackageSource, WinGetSource>();
        services.AddSingleton<IPackageSource, MicrosoftStoreSource>();
        services.AddSingleton<IPackageSource, ChocolateySource>();
        services.AddSingleton<IPackageSource, GitHubSource>();
        services.AddSingleton<IPackageSource, ScoopSource>();

        return services;
    }
}

/// <summary>Minimal rolling file logger so operations leave a durable trail on disk.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly object _gate = new();

    public FileLoggerProvider(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        Cleanup();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, _directory, _gate);

    public void Dispose() { }

    private void Cleanup()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_directory, "app-*.log"))
            {
                if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-7)) File.Delete(file);
            }
        }
        catch { }
    }

    private sealed class FileLogger : ILogger
    {
        private readonly string _category;
        private readonly string _directory;
        private readonly object _gate;

        public FileLogger(string category, string directory, object gate)
        {
            _category = category;
            _directory = directory;
            _gate = gate;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            try
            {
                var line = $"{DateTimeOffset.Now:O} [{logLevel}] {_category}: {formatter(state, exception)}";
                if (exception is not null) line += Environment.NewLine + exception;
                var file = Path.Combine(_directory, $"app-{DateTime.Now:yyyyMMdd}.log");
                lock (_gate)
                {
                    File.AppendAllText(file, line + Environment.NewLine);
                }
            }
            catch { /* logging must never throw */ }
        }
    }
}
