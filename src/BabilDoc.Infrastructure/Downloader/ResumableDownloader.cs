using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using BabilDoc.Core.Contracts;

namespace BabilDoc.Infrastructure.Downloader;

/// <summary>
/// Downloads files with HTTP Range resume support, .part intermediate caching, and real-time telemetry.
/// </summary>
public sealed class ResumableDownloader
{
    private readonly HttpClient _httpClient;
    private const int BufferSize = 65536;

    public ResumableDownloader(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient();
    }

    /// <summary>
    /// Executes a resumable download, reporting real-time telemetry to the caller.
    /// </summary>
    public async Task<bool> DownloadAsync(
        string url,
        string targetPath,
        string? componentKey = null,
        string? title = null,
        string? expectedSha256 = null,
        IProgress<DownloadTelemetryItem>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        var key = componentKey ?? Path.GetFileName(targetPath);
        var displayTitle = title ?? key;
        var partPath = targetPath + ".part";

        var dir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        long existingBytes = 0;
        if (File.Exists(partPath))
        {
            existingBytes = new FileInfo(partPath).Length;
        }

        var telemetry = new DownloadTelemetryItem
        {
            ComponentKey = key,
            Title = displayTitle,
            SourceUrl = url,
            LocalTargetPath = targetPath,
            BytesReceived = existingBytes,
            StageStatus = "Connecting"
        };
        progress?.Report(telemetry);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existingBytes > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existingBytes, null);
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            // Handle HTTP 416 when zero-byte or already-complete .part files match Content-Range length.
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                long? remoteLength = response.Content.Headers.ContentRange?.Length;
                if (remoteLength.HasValue && remoteLength.Value == existingBytes)
                {
                    if (!File.Exists(partPath))
                    {
                        await File.WriteAllBytesAsync(partPath, Array.Empty<byte>(), ct).ConfigureAwait(false);
                    }

                    if (!await VerifyChecksumAsync(partPath, expectedSha256, telemetry, progress, ct).ConfigureAwait(false))
                    {
                        return false;
                    }

                    MovePartToTarget(partPath, targetPath);
                    telemetry.TotalBytes = remoteLength.Value;
                    telemetry.BytesReceived = remoteLength.Value;
                    telemetry.StageStatus = "Completed";
                    telemetry.ProgressPercentage = 100.0;
                    telemetry.SpeedMBps = 0;
                    telemetry.EstimatedTimeRemaining = TimeSpan.Zero;
                    progress?.Report(telemetry);
                    return true;
                }

                // Stale or oversized .part file: discard and restart from byte 0.
                if (File.Exists(partPath))
                {
                    File.Delete(partPath);
                }
                return await DownloadAsync(url, targetPath, componentKey, title, expectedSha256, progress, ct).ConfigureAwait(false);
            }

            long totalBytes;
            bool isResume = response.StatusCode == HttpStatusCode.PartialContent;

            if (isResume)
            {
                // Range accepted by server
                totalBytes = response.Content.Headers.ContentRange?.Length
                             ?? (existingBytes + (response.Content.Headers.ContentLength ?? 0));
            }
            else
            {
                // Server responded with 200 OK or does not support Range; restart from byte 0
                response.EnsureSuccessStatusCode();
                totalBytes = response.Content.Headers.ContentLength ?? 0;
                existingBytes = 0;
            }

            telemetry.TotalBytes = totalBytes;
            telemetry.BytesReceived = existingBytes;
            telemetry.StageStatus = "Downloading";

            var fileMode = isResume ? FileMode.Append : FileMode.Create;
            await using (var fileStream = new FileStream(partPath, fileMode, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
            await using (var networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            {
                var buffer = new byte[BufferSize];
                var stopwatch = Stopwatch.StartNew();
                long bytesReceived = existingBytes;
                long windowStartBytes = existingBytes;
                long windowStartTimeMs = 0;
                double currentSpeedMBps = 0;

                int bytesRead;
                while ((bytesRead = await networkStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    bytesReceived += bytesRead;

                    var elapsedMs = stopwatch.ElapsedMilliseconds;
                    var windowDurationMs = elapsedMs - windowStartTimeMs;

                    // Update rolling speed calculation every 250ms
                    if (windowDurationMs >= 250)
                    {
                        var windowBytes = bytesReceived - windowStartBytes;
                        var seconds = windowDurationMs / 1000.0;
                        currentSpeedMBps = (windowBytes / (1024.0 * 1024.0)) / seconds;

                        windowStartBytes = bytesReceived;
                        windowStartTimeMs = elapsedMs;
                    }

                    telemetry.BytesReceived = bytesReceived;
                    telemetry.SpeedMBps = Math.Round(currentSpeedMBps, 2);
                    telemetry.ProgressPercentage = totalBytes > 0 ? Math.Round((double)bytesReceived / totalBytes * 100.0, 2) : 0;

                    if (currentSpeedMBps > 0.01 && totalBytes > bytesReceived)
                    {
                        var remainingBytes = totalBytes - bytesReceived;
                        var remainingSeconds = (remainingBytes / (1024.0 * 1024.0)) / currentSpeedMBps;
                        telemetry.EstimatedTimeRemaining = TimeSpan.FromSeconds(Math.Min(remainingSeconds, 86400));
                    }

                    progress?.Report(telemetry);
                }
            }

            // Verify integrity if hash provided
            if (!await VerifyChecksumAsync(partPath, expectedSha256, telemetry, progress, ct).ConfigureAwait(false))
            {
                return false;
            }

            MovePartToTarget(partPath, targetPath);

            telemetry.StageStatus = "Completed";
            telemetry.ProgressPercentage = 100.0;
            telemetry.SpeedMBps = 0;
            telemetry.EstimatedTimeRemaining = TimeSpan.Zero;
            progress?.Report(telemetry);

            return true;
        }
        catch (OperationCanceledException)
        {
            telemetry.StageStatus = "Paused";
            telemetry.SpeedMBps = 0;
            progress?.Report(telemetry);
            throw;
        }
        catch (Exception ex)
        {
            telemetry.StageStatus = $"Failed: {ex.Message}";
            telemetry.SpeedMBps = 0;
            progress?.Report(telemetry);
            throw;
        }
    }

    private static async Task<bool> VerifyChecksumAsync(
        string partPath,
        string? expectedSha256,
        DownloadTelemetryItem telemetry,
        IProgress<DownloadTelemetryItem>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return true;
        }

        telemetry.StageStatus = "Verifying";
        progress?.Report(telemetry);

        using var sha256 = SHA256.Create();
        await using var stream = File.OpenRead(partPath);
        var hashBytes = await sha256.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        var actualHash = Convert.ToHexString(hashBytes);

        if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            telemetry.StageStatus = $"HashMismatch: expected {expectedSha256}, got {actualHash}";
            progress?.Report(telemetry);
            return false;
        }

        return true;
    }

    private static void MovePartToTarget(string partPath, string targetPath)
    {
        if (File.Exists(targetPath))
        {
            File.Delete(targetPath);
        }
        File.Move(partPath, targetPath);
    }
}
