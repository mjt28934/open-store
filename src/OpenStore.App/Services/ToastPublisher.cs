using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using OpenStore.Core.Services;

namespace OpenStore.App.Services;

/// <summary>
/// Windows toast notifications through the Windows App SDK. Registration is best-effort:
/// unpackaged builds may not be registered, in which case the in-app activity feed still
/// records everything and the app keeps working.
/// </summary>
public sealed class ToastPublisher : IToastPublisher
{
    private readonly ILogger<ToastPublisher> _logger;
    private bool _initialized;

    public ToastPublisher(ILogger<ToastPublisher> logger) => _logger = logger;

    private void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            AppNotificationManager.Default.Register();
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Windows toast registration is unavailable here; the in-app activity feed still records events.");
        }
    }

    public Task ShowAsync(string title, string message, ToastGlyph glyph, CancellationToken ct = default)
    {
        EnsureInitialized();
        try
        {
            var builder = new AppNotificationBuilder().AddText(title).AddText(message);
            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not show toast notification");
        }
        return Task.CompletedTask;
    }
}
