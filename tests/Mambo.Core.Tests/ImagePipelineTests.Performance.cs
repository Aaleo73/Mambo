using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Mambo.Core.Contracts;
using Mambo.Core.Images;
using Mambo.Core.Persistence;
using Mambo.Core.Session;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class ImagePipelineTests
{
    [Fact]
    public async Task MeasuresLoopbackImageDeliveryPersistenceAndTrim()
    {
        var directory = Environment.GetEnvironmentVariable("MAMBO_IMAGE_PERF_REPORT");
        Assert.SkipUnless(!string.IsNullOrEmpty(directory), "设置 MAMBO_IMAGE_PERF_REPORT=<目录> 以记录本地图片管线耗时。");
        var token = TestContext.Current.CancellationToken;
        var rows = new List<string>
        {
            "run,scenario,payloadBytes,downloadToEofMs,eofToDeliveryMs,requestToDeliveryMs,atomicWriteMs,requestToDiskSettledMs,reopenedDiskHitMs,evictedFiles"
        };
        for (var run = 0; run <= 5; run++)
        {
            foreach (var trim in new[] { run % 2 != 0, run % 2 == 0 })
            {
                var row = await MeasureImageAsync(run, trim, token);
                if (run > 0) rows.Add(row);
            }
        }
        Directory.CreateDirectory(directory!);
        await File.WriteAllLinesAsync(Path.Combine(directory!, "image-pipeline.csv"), rows, token);
    }

    private static async Task<string> MeasureImageAsync(int run, bool trim, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var sandbox = new Sandbox();
        var payload = new byte[256 * 1024];
        Random.Shared.NextBytes(payload);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var accounts = new AccountContext();
        using var fixture = Account();
        accounts.Set(new(fixture.Secret with { ServerAddress = $"http://127.0.0.1:{port}" }));
        var server = SendOneImageAsync(listener, payload, ct);
        // Two v1 records cross the check interval. In the trim case the disk budget fits just one.
        var checkBytes = trim ? 2 * (payload.Length + 16) : 4 * payload.Length;
        var budget = trim ? payload.Length + payload.Length / 2 : 4 * payload.Length;
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var atomicWriteMs = 0d;
        await using var cache = new ImageByteCache(sandbox.Paths, clock, new(DiskBytes: budget, DiskCheckBytes: checkBytes),
            async (path, data, cancellation) =>
            {
                var start = Stopwatch.GetTimestamp();
                await AtomicFile.WriteAsync(path, data, cancellationToken: cancellation);
                atomicWriteMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            });
        await cache.StoreAsync(Key("seed", "v1"), payload, cancellationToken: ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        using var timing = new ImageTimingHandler();
        await using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: timing);
        ImageRef cover = new("cover", ImageKind.Primary, "v1");
        var requestStart = Stopwatch.GetTimestamp();
        var delivered = await fetcher.FetchAsync(cover, 160, cancellationToken: ct);
        var returned = Stopwatch.GetTimestamp();
        await cache.WaitForPendingWritesAsync().WaitAsync(ct);
        var settled = Stopwatch.GetTimestamp();
        await server;
        Assert.True(delivered.Span.SequenceEqual(payload));
        var evictions = 2 - Directory.EnumerateFiles(sandbox.Paths.Images, "*.img", SearchOption.AllDirectories).Count();
        Assert.Equal(trim ? 1 : 0, evictions);
        Assert.InRange(timing.EndOfBody, requestStart, returned);
        using var reopened = new ImageByteCache(sandbox.Paths, clock);
        var key = new ImageRequestKey(accounts.Current!.Address.Uri.AbsoluteUri, cover.ItemId, cover.Kind, cover.Tag, 160);
        var readStart = Stopwatch.GetTimestamp();
        var disk = await reopened.TryGetAsync(key, ct);
        var diskMs = Stopwatch.GetElapsedTime(readStart).TotalMilliseconds;
        Assert.True(disk.HasValue && disk.Value.Span.SequenceEqual(payload));
        var downloadedMs = Stopwatch.GetElapsedTime(requestStart, timing.EndOfBody).TotalMilliseconds;
        var overheadMs = Stopwatch.GetElapsedTime(timing.EndOfBody, returned).TotalMilliseconds;
        var deliveryMs = Stopwatch.GetElapsedTime(requestStart, returned).TotalMilliseconds;
        var settledMs = Stopwatch.GetElapsedTime(requestStart, settled).TotalMilliseconds;
        return string.Create(CultureInfo.InvariantCulture,
            $"{run},{(trim ? "Trim" : "Normal")},{payload.Length},{downloadedMs:F4},{overheadMs:F4},{deliveryMs:F4},{atomicWriteMs:F4},{settledMs:F4},{diskMs:F4},{evictions}");
    }

    private static async Task SendOneImageAsync(TcpListener listener, byte[] payload, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        using var stream = client.GetStream();
        using var request = new StreamReader(stream, leaveOpen: true);
        while (await request.ReadLineAsync(token) is { Length: > 0 }) { }
        var headers = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nContent-Type: image/jpeg\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(headers, token);
        await stream.WriteAsync(payload, token);
    }

    private sealed class ImageTimingHandler() : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        public long EndOfBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            var source = response.Content;
            var stream = await source.ReadAsStreamAsync(token);
            var content = new StreamContent(new TimedResponseStream(stream, source, () => EndOfBody = Stopwatch.GetTimestamp()));
            foreach (var header in source.Headers) content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Content = content;
            return response;
        }
    }

    private sealed class TimedResponseStream(Stream inner, HttpContent owner, Action eof) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var count = await inner.ReadAsync(buffer, token);
            if (count == 0) eof();
            return count;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) owner.Dispose();
            base.Dispose(disposing);
        }
    }
}
