namespace OpenStore.Core.Services;

/// <summary>
/// Abstraction for Windows toast notifications. Implemented in the app layer with the Windows
/// App SDK notification APIs; the core keeps a no-op default so tests and headless runs work.
/// </summary>
public interface IToastPublisher
{
    Task ShowAsync(string title, string message, ToastGlyph glyph, CancellationToken ct = default);
}

public sealed class NullToastPublisher : IToastPublisher
{
    public Task ShowAsync(string title, string message, ToastGlyph glyph, CancellationToken ct = default) => Task.CompletedTask;
}
