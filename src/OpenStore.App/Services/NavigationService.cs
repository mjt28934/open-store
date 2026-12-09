using Microsoft.Extensions.DependencyInjection;
using OpenStore.App.ViewModels;
using OpenStore.Core.Models;

namespace OpenStore.App.Services;

/// <summary>
/// Navigates the shell and resolves page/view-model pairs. Pages are created by the shell;
/// this service only maps route names to types and builds the matching view model.
/// </summary>
public sealed class NavigationService
{
    private readonly IServiceProvider _services;

    public NavigationService(IServiceProvider services) => _services = services;

    public string CurrentRoute { get; private set; } = "home";
    public object? CurrentParameter { get; private set; }

    public event EventHandler<NavigationRequest>? Navigated;

    public Type ResolvePageType(string route) => route.ToLowerInvariant() switch
    {
        "home" => typeof(Views.HomePage),
        "discover" => typeof(Views.DiscoverPage),
        "applications" => typeof(Views.ApplicationsPage),
        "updates" => typeof(Views.UpdatesPage),
        "installed" => typeof(Views.InstalledPage),
        "downloads" => typeof(Views.DownloadsPage),
        "categories" => typeof(Views.CategoriesPage),
        "sources" => typeof(Views.SourcesPage),
        "settings" => typeof(Views.SettingsPage),
        "details" => typeof(Views.DetailsPage),
        _ => typeof(Views.HomePage),
    };

    public PageViewModel CreateViewModel(string route, object? parameter)
    {
        if (string.Equals(route, "details", StringComparison.OrdinalIgnoreCase))
        {
            var vm = _services.GetRequiredService<DetailsViewModel>();
            if (parameter is DetailsRequest request) vm.Load(request);
            return vm;
        }

        PageViewModel viewModel = route.ToLowerInvariant() switch
        {
            "home" => _services.GetRequiredService<HomeViewModel>(),
            "discover" => _services.GetRequiredService<DiscoverViewModel>(),
            "applications" => _services.GetRequiredService<ApplicationsViewModel>(),
            "updates" => _services.GetRequiredService<UpdatesViewModel>(),
            "installed" => _services.GetRequiredService<InstalledViewModel>(),
            "downloads" => _services.GetRequiredService<DownloadsViewModel>(),
            "categories" => _services.GetRequiredService<CategoriesViewModel>(),
            "sources" => _services.GetRequiredService<SourcesViewModel>(),
            "settings" => _services.GetRequiredService<SettingsViewModel>(),
            _ => _services.GetRequiredService<HomeViewModel>(),
        };

        if (viewModel is DiscoverViewModel discover && parameter is string text && text.Length > 0)
        {
            discover.SetInitialQuery(text);
        }
        if (viewModel is CategoriesViewModel categories && parameter is string category && category.Length > 0)
        {
            categories.SelectedCategory = category;
        }
        return viewModel;
    }

    public void Navigate(string route, object? parameter = null)
    {
        CurrentRoute = route;
        CurrentParameter = parameter;
        Navigated?.Invoke(this, new NavigationRequest(route, parameter));
    }
}

public sealed record NavigationRequest(string Route, object? Parameter);

/// <summary>Parameters for the application details page.</summary>
public sealed record DetailsRequest(PackageSourceKind Source, string PackageId, string? Name = null, string? Version = null);
