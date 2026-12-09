using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Models;
using OpenStore.Core.Services;

namespace OpenStore.App.Services;

/// <summary>
/// Shared install/update entry points for cards and simple buttons. Cards own their own
/// action so they can be dropped into any grid or list without binding a command from a
/// page-level view model. Every call goes through the real operation service.
/// </summary>
public static class PackageActions
{
    public static async Task<InstallResult> InstallAsync(Package package, bool isUpdate = false)
    {
        var settings = App.Services.GetRequiredService<SettingsService>();
        var operations = App.Services.GetRequiredService<OperationService>();
        var logger = App.Services.GetRequiredService<ILoggerFactory>().CreateLogger("PackageActions");

        try
        {
            package.InstallState = InstallState.Installing;
            var result = await operations.InstallAsync(package, settings.Current.PreferSilentInstall, isUpdate);
            package.InstallState = result.Success
                ? InstallState.Installed
                : result.UserCancelled ? InstallState.NotInstalled : InstallState.Failed;

            if (result.Success)
            {
                package.IsInstalled = true;
                package.InstalledVersion = result.InstalledVersion ?? package.Version;
            }
            else if (!result.UserCancelled)
            {
                logger.LogWarning("Install failed for {Package}: {Message}", package.PackageId, result.Message);
                await App.Services.GetRequiredService<NotificationService>().NotifyAsync(
                    isUpdate ? "Update failed" : "Installation failed",
                    $"{package.Name} — {result.Message}",
                    NotificationKind.InstallError);
            }
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Install threw for {Package}", package.PackageId);
            package.InstallState = InstallState.Failed;
            return InstallResult.Fail(ex.Message);
        }
    }

    public static async Task<InstallResult> UninstallAsync(InstalledApp app)
    {
        var operations = App.Services.GetRequiredService<OperationService>();
        try
        {
            return await operations.UninstallAsync(app);
        }
        catch (Exception ex)
        {
            return InstallResult.Fail(ex.Message);
        }
    }

    /// <summary>Opens any package in the details page.</summary>
    public static void Open(Package package) =>
        App.Services.GetRequiredService<NavigationService>()
            .Navigate("details", new DetailsRequest(package.Source, package.PackageId, package.Name, package.Version));

    public static void Navigate(string route, object? parameter = null) =>
        App.Services.GetRequiredService<NavigationService>().Navigate(route, parameter);
}
