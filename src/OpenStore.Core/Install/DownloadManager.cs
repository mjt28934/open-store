using Microsoft.Extensions.Logging;
using OpenStore.Core.Internal;
using OpenStore.Core.Models;
using OpenStore.Core.Security;
using OpenStore.Core.Services;

namespace OpenStore.Core.Install;

/// <summary>
/// Downloads a URL to disk with resume support, progress, speed tracking and strict HTTPS.
/// Used by the GitHub installer path and by any direct-download source.
/// </summary>
public sealed class DownloadManager
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly SettingsService _settings;
    private readonly ILogger<DownloadManager> _logger;

    public DownloadManager(IHttpClientFactory httpFactory, SettingsService settings, ILogger<DownloadManager> logger)
    {
        _httpFactory = httpFactory;
        _settings = settings;
        _logger = logger;
    }

    public sealed record DownloadRequest(string Url, string FileName, string? Sha256 = null, long? ExpectedSize = null);
    public sealed record DownloadProgress(long BytesReceived, long? TotalBytes, double BytesPerSecond, TimeSpan? Remaining, string? Stage);

    public async Task<string> DownloadAsync(DownloadRequest request, IProgress<DownloadProgress>? progress, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("The download URL is not valid.");
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Only HTTPS downloads are allowed.");

        var directory = Path.Combine(_settings.Current.AbsoluteDownloadDirectory, "installers");
        Directory.CreateDirectory(directory);

        var safeName = string.Join('_', request.FileName.Split(Path.GetInvalidFileNameChars()));
        var target = Path.Combine(directory, safeName);
        var partial = target + ".partial";

        var resumeFrom = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        var client = _httpFactory.CreateClient("download");

        using var message = new HttpRequestMessage(HttpMethod.Get, uri);
        if (resumeFrom > 0) message.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(resumeFrom, null);

        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength is long len ? len + resumeFrom : request.ExpectedSize;
        var mode = resumeFrom > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent
            ? FileMode.Append
            : FileMode.Create;
        if (mode == FileMode.Create) resumeFrom = 0;

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(partial, mode, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);

        var buffer = new byte[128 * 1024];
        long received = resumeFrom;
        var started = DateTimeOffset.UtcNow;
        var speedWindow = new Queue<(DateTimeOffset Time, long Bytes)>();
        speedWindow.Enqueue((started, received));
        var lastReport = DateTimeOffset.MinValue;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;

            var now = DateTimeOffset.UtcNow;
            speedWindow.Enqueue((now, received));
            while (speedWindow.Count > 0 && now - speedWindow.Peek().Time > TimeSpan.FromSeconds(3)) speedWindow.Dequeue();

            if (now - lastReport > TimeSpan.FromMilliseconds(150))
            {
                lastReport = now;
                var (speed, remaining) = EstimateSpeed(speedWindow, received, total);
                progress?.Report(new DownloadProgress(received, total, speed, remaining, "Downloading"));
            }
        }

        await output.FlushAsync(ct).ConfigureAwait(false);
        output.Close();

        progress?.Report(new DownloadProgress(received, total, 0, TimeSpan.Zero, "Verifying"));

        if (request.Sha256 is { Length: > 0 } && _settings.Current.VerifyChecksums)
        {
            var hash = await SignatureVerifier.ComputeSha256Async(partial, null, ct).ConfigureAwait(false);
            if (!SignatureVerifier.HashMatches(request.Sha256, hash))
            {
                File.Delete(partial);
                throw new InvalidOperationException("The downloaded file failed its SHA-256 integrity check and was deleted.");
            }
        }

        if (File.Exists(target)) File.Delete(target);
        File.Move(partial, target);
        _logger.LogInformation("Downloaded {File} ({Size} bytes)", target, received);
        return target;
    }

    private static (double BytesPerSecond, TimeSpan? Remaining) EstimateSpeed(Queue<(DateTimeOffset Time, long Bytes)> window, long received, long? total)
    {
        if (window.Count < 2) return (0, null);
        var first = window.Peek();
        var last = window.Last();
        var elapsed = (last.Time - first.Time).TotalSeconds;
        if (elapsed <= 0) return (0, null);
        var speed = (last.Bytes - first.Bytes) / elapsed;
        TimeSpan? remaining = total is { } t && speed > 1 ? TimeSpan.FromSeconds(Math.Max(0, (t - received) / speed)) : null;
        return (speed, remaining);
    }
}
