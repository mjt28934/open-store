using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using OpenStore.App.Services;
using OpenStore.App.ViewModels;
using OpenStore.App.Views;
using OpenStore.Core;
using OpenStore.Core.Data;
using OpenStore.Core.Inventory;
using OpenStore.Core.Services;

namespace OpenStore.App;

/// <summary>
/// Application entry point. All services are constructed before the first window is shown,
/// and expensive work (database, inventory) runs in the background so startup stays fast.
/// </summary>
public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;

    public static IServiceProvider Services { get; private set; } = null!;
    public static AppWindowService Windows { get; private set; } = null!;

    public App()
    {
        InitializeComponent();

        Services = BuildServices();
        Windows = Services.GetRequiredService<AppWindowService>();
        UnhandledException += OnUnhandledException;
    }

    private static IServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Information).AddDebug());
        services.AddOpenStoreCore();
        services.AddSingleton<AppWindowService>();
        services.AddSingleton<NavigationService>();
        services.AddSingleton<IToastPublisher, ToastPublisher>();

        services.AddSingleton<ShellViewModel>();
        services.AddTransient<HomeViewModel>();
        services.AddTransient<DiscoverViewModel>();
        services.AddTransient<DetailsViewModel>();
        services.AddTransient<ApplicationsViewModel>();
        services.AddTransient<UpdatesViewModel>();
        services.AddTransient<InstalledViewModel>();
        services.AddTransient<DownloadsViewModel>();
        services.AddTransient<CategoriesViewModel>();
        services.AddTransient<SourcesViewModel>();
        services.AddTransient<SettingsViewModel>();

        return services.BuildServiceProvider();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!AcquireSingleInstance())
        {
            Windows.FocusExisting();
            Exit();
            return;
        }

        var window = new MainWindow();
        Windows.Attach(window);
        window.Activate();

        _ = WarmUpAsync();
    }

    private static bool AcquireSingleInstance()
    {
        try
        {
            _singleInstanceMutex = new Mutex(true, @"Local\OpenStore.SingleInstance", out var created);
            return created;
        }
        catch
        {
            return true;
        }
    }

    private static async Task WarmUpAsync()
    {
        try
        {
            await Services.GetRequiredService<CatalogRepository>().EnsureCreatedAsync().ConfigureAwait(false);
            await Services.GetRequiredService<InstalledAppScanner>().ScanAsync(false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Services.GetRequiredService<ILoggerFactory>().CreateLogger("App").LogWarning(ex, "Warm-up failed");
        }
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Services.GetRequiredService<ILoggerFactory>().CreateLogger("App").LogError(e.Exception, "Unhandled UI exception");
        Windows?.ReportError(e.Exception);
    }
}
