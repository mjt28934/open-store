using Microsoft.Extensions.Logging;
using OpenStore.Core.Data;
using OpenStore.Core.Models;

namespace OpenStore.Core.Services;

/// <summary>Publishes in-app activity and (when available) Windows toast notifications.</summary>
public sealed class NotificationService
{
    private readonly CatalogRepository _repository;
    private readonly SettingsService _settings;
    private readonly ILogger<NotificationService> _logger;
    private readonly IToastPublisher _toasts;

    public NotificationService(CatalogRepository repository, SettingsService settings, ILogger<NotificationService> logger, IToastPublisher toasts)
    {
        _repository = repository;
        _settings = settings;
        _logger = logger;
        _toasts = toasts;
    }

    public event EventHandler? NotificationsChanged;

    public async Task NotifyAsync(string title, string message, NotificationKind kind, CancellationToken ct = default)
    {
        var allowed = kind switch
        {
            NotificationKind.InstallSuccess => _settings.Current.NotifyInstallCompleted,
            NotificationKind.InstallError => _settings.Current.NotifyInstallFailed,
            NotificationKind.DownloadSuccess => _settings.Current.NotifyDownloadCompleted,
            NotificationKind.DownloadError => _settings.Current.NotifyDownloadFailed,
            NotificationKind.UpdateAvailable => _settings.Current.NotifyWhenUpdatesAvailable,
            _ => true,
        };
        if (!allowed) return;

        await _repository.AddNotificationAsync(title, message, kind.ToString().ToLowerInvariant(), ct).ConfigureAwait(false);
        NotificationsChanged?.Invoke(this, EventArgs.Empty);

        var glyph = kind switch
        {
            NotificationKind.InstallSuccess => ToastGlyph.Check,
            NotificationKind.InstallError or NotificationKind.DownloadError => ToastGlyph.Error,
            NotificationKind.UpdateAvailable => ToastGlyph.Update,
            _ => ToastGlyph.Download,
        };
        await _toasts.ShowAsync(title, message, glyph, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<NotificationRecord>> GetRecentAsync(int count = 30, CancellationToken ct = default) =>
        _repository.GetNotificationsAsync(count, ct);

    public Task<int> GetUnreadCountAsync(CancellationToken ct = default) => _repository.GetUnreadNotificationCountAsync(ct);

    public async Task MarkAllReadAsync(CancellationToken ct = default)
    {
        await _repository.MarkNotificationsReadAsync(ct).ConfigureAwait(false);
        NotificationsChanged?.Invoke(this, EventArgs.Empty);
    }
}

public enum NotificationKind
{
    InstallSuccess,
    InstallError,
    DownloadSuccess,
    DownloadError,
    UpdateAvailable,
    Info,
}

public enum ToastGlyph
{
    Check,
    Error,
    Update,
    Download,
}
