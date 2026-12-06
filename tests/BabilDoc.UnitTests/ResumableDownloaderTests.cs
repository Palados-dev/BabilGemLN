using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using BabilDoc.Core.Contracts;
using BabilDoc.Infrastructure.Downloader;

namespace BabilDoc.UnitTests;

public class ResumableDownloaderTests : IDisposable
{
    private readonly string _testDir;

    public ResumableDownloaderTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "BabilDoc_DownloaderTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDir))
            {
                Directory.Delete(_testDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Cleanup warning for '{0}': {1}", _testDir, ex.Message);
        }
    }

    [Fact]
    public async Task DownloadAsync_FullFile_DownloadsAndAtomicallyRenamesTarget()
    {
        var sourcePayload = new byte[128 * 1024];
        Random.Shared.NextBytes(sourcePayload);

        var handler = new MockRangeHttpMessageHandler(sourcePayload);
        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        var targetFile = Path.Combine(_testDir, "full_model.bin");
        var partFile = targetFile + ".part";

        var telemetryList = new List<DownloadTelemetryItem>();
        var progress = new Progress<DownloadTelemetryItem>(telemetryList.Add);

        var success = await downloader.DownloadAsync(
            "https://fake.repo/model.bin",
            targetFile,
            componentKey: "test-model",
            progress: progress);

        Assert.True(success);
        Assert.True(File.Exists(targetFile));
        Assert.False(File.Exists(partFile));
        Assert.Equal(sourcePayload, await File.ReadAllBytesAsync(targetFile));
    }

    [Fact]
    public async Task DownloadAsync_ResumesFromExistingPart_WhenServerReturns206()
    {
        var totalSize = 200 * 1024;
        var sourcePayload = new byte[totalSize];
        for (int i = 0; i < totalSize; i++)
        {
            sourcePayload[i] = (byte)(i % 251);
        }

        var existingPartBytes = 50 * 1024; // 50 KB already downloaded
        var targetFile = Path.Combine(_testDir, "resumable.bin");
        var partFile = targetFile + ".part";

        await File.WriteAllBytesAsync(partFile, sourcePayload.AsSpan(0, existingPartBytes).ToArray());

        var handler = new MockRangeHttpMessageHandler(sourcePayload, supportsRange: true);
        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        var success = await downloader.DownloadAsync(
            "https://fake.repo/resumable.bin",
            targetFile,
            componentKey: "test-resume");

        Assert.True(success);
        Assert.NotNull(handler.LastRequestedRange);
        Assert.Equal(existingPartBytes, handler.LastRequestedRange.From);

        Assert.True(File.Exists(targetFile));
        Assert.False(File.Exists(partFile));
        Assert.Equal(sourcePayload, await File.ReadAllBytesAsync(targetFile));
    }

    [Fact]
    public async Task DownloadAsync_RestartsFromBeginning_WhenServerReturns200InsteadOf206()
    {
        var totalSize = 100 * 1024;
        var sourcePayload = new byte[totalSize];
        Random.Shared.NextBytes(sourcePayload);

        var targetFile = Path.Combine(_testDir, "no_range.bin");
        var partFile = targetFile + ".part";

        // Corrupted or partial file already on disk
        await File.WriteAllBytesAsync(partFile, new byte[] { 0xAA, 0xBB, 0xCC, 0xDD });

        var handler = new MockRangeHttpMessageHandler(sourcePayload, supportsRange: false);
        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        var success = await downloader.DownloadAsync(
            "https://fake.repo/no_range.bin",
            targetFile,
            componentKey: "test-no-range");

        Assert.True(success);
        Assert.True(File.Exists(targetFile));
        Assert.Equal(sourcePayload, await File.ReadAllBytesAsync(targetFile));
    }

    [Fact]
    public async Task DownloadAsync_VerifiesSha256Checksum()
    {
        var payload = new byte[32 * 1024];
        Random.Shared.NextBytes(payload);
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(payload));

        var handler = new MockRangeHttpMessageHandler(payload);
        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        var targetFile = Path.Combine(_testDir, "verified.bin");

        var success = await downloader.DownloadAsync(
            "https://fake.repo/verified.bin",
            targetFile,
            expectedSha256: expectedSha256);

        Assert.True(success);
        Assert.True(File.Exists(targetFile));

        // Now test with invalid hash
        var targetFileBad = Path.Combine(_testDir, "corrupted.bin");
        var badHash = "0000000000000000000000000000000000000000000000000000000000000000";

        var badSuccess = await downloader.DownloadAsync(
            "https://fake.repo/verified.bin",
            targetFileBad,
            expectedSha256: badHash);

        Assert.False(badSuccess);
        Assert.False(File.Exists(targetFileBad));
    }

    [Fact]
    public async Task DownloadAsync_WhenCancelled_PreservesPartFile()
    {
        var payload = new byte[500 * 1024];
        var handler = new MockRangeHttpMessageHandler(payload, delayInStreamMs: 500);
        using var client = new HttpClient(handler);
        var downloader = new ResumableDownloader(client);

        var targetFile = Path.Combine(_testDir, "cancelled.bin");
        var partFile = targetFile + ".part";

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await downloader.DownloadAsync("https://fake.repo/cancelled.bin", targetFile, ct: cts.Token);
        });

        Assert.True(File.Exists(partFile));
        Assert.False(File.Exists(targetFile));
    }

    private sealed class MockRangeHttpMessageHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;
        private readonly bool _supportsRange;
        private readonly int _delayInStreamMs;

        public RangeItemHeaderValue? LastRequestedRange { get; private set; }

        public MockRangeHttpMessageHandler(byte[] payload, bool supportsRange = true, int delayInStreamMs = 0)
        {
            _payload = payload;
            _supportsRange = supportsRange;
            _delayInStreamMs = delayInStreamMs;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestedRange = request.Headers.Range?.Ranges.FirstOrDefault();

            if (LastRequestedRange?.From != null && _supportsRange)
            {
                long from = LastRequestedRange.From.Value;
                long to = LastRequestedRange.To ?? (_payload.Length - 1);
                long rangeLen = Math.Max(0, to - from + 1);

                var slice = new byte[rangeLen];
                Array.Copy(_payload, from, slice, 0, rangeLen);

                var stream = _delayInStreamMs > 0 ? (Stream)new SlowStream(slice, _delayInStreamMs) : new MemoryStream(slice);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(stream)
                };

                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, _payload.Length);
                response.Content.Headers.ContentLength = rangeLen;
                return Task.FromResult(response);
            }

            var fullStream = _delayInStreamMs > 0 ? (Stream)new SlowStream(_payload, _delayInStreamMs) : new MemoryStream(_payload);
            var fullResponse = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(fullStream)
            };
            fullResponse.Content.Headers.ContentLength = _payload.Length;
            return Task.FromResult(fullResponse);
        }
    }

    private sealed class SlowStream : MemoryStream
    {
        private readonly int _delayMs;
        private bool _firstChunkRead;

        public SlowStream(byte[] buffer, int delayMs) : base(buffer)
        {
            _delayMs = delayMs;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_firstChunkRead)
            {
                _firstChunkRead = true;
                var slice = Math.Min(buffer.Length, 1024);
                return await base.ReadAsync(buffer[..slice], cancellationToken);
            }

            await Task.Delay(_delayMs, cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
