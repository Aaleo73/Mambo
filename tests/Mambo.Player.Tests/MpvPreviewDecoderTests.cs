using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using Mambo.Player.LibMpv;
using Xunit;

namespace Mambo.Player.Tests;

public sealed class MpvPreviewDecoderTests
{
    [Fact]
    public async Task IndependentPausedDecoderSeeksAcrossAuthenticatedRangesAndRecoversAfterCanceledSeek()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "mpv", "libmpv-2.dll")),
            "缺少真实内置播放器组件。");
        var token = TestContext.Current.CancellationToken;
        await using var origin = new RangeOrigin();
        await using var main = await LibMpvEngine.CreateAsync(headless: true, enableAudio: false,
            optionOverrides: new Dictionary<string, string> { ["pause"] = "yes" }, cancellationToken: token);
        var mainId = await main.LoadAsync("av://lavfi:color=size=128x72:rate=8", LoadMode.Replace, [], token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await foreach (var message in main.Events.ReadAllAsync(timeout.Token))
            if (message is EngineEvent.PlaybackRestart) break;
        var mainTime = Assert.IsType<MpvValue.Number>(main.Core.GetProperty("time-pos"));
        await using var decoder = main.CreatePreviewDecoder(new(origin.Address, new Dictionary<string, string>
        { ["X-Preview-Fixture"] = "range-test" }, 0));
        Assert.Equal(0, origin.BytesSent);
        Color(await Frame(1), 2); // red in BGRA

        // Cancel after the actual far seek has reached the origin, but before the blue frame is decoded.
        var gate = origin.HoldNextRange();
        using var cancelSeek = CancellationTokenSource.CreateLinkedTokenSource(token);
        var far = decoder.GetFrameAsync(TimeSpan.FromSeconds(28).Ticks, cancelSeek.Token);
        try
        {
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            cancelSeek.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => far.WaitAsync(TimeSpan.FromSeconds(1), token));
        }
        finally { gate.Resume.TrySetResult(); }

        Color(await Frame(3), 2);
        Color(await Frame(30), 0); // blue
        Color(await Frame(RangeOrigin.Duration), 1); // only the final frame is green
        Assert.True(origin.BytesSent < origin.Length);
        Assert.Equal(mainId, main.Core.CurrentEntryId);
        Assert.Equal(mainTime, main.Core.GetProperty("time-pos"));
        Assert.Equal(new MpvValue.Flag(true), main.Core.GetProperty("pause"));
        await decoder.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Frame(0));

        Task<PlaybackPreviewFrame?> Frame(int seconds) => decoder.GetFrameAsync(TimeSpan.FromSeconds(seconds).Ticks, token);
    }

    [Fact]
    public async Task SeekReturnsTheRequestedFrameWithoutWaitingForTheUnusedTailOfTheRange()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "mpv", "libmpv-2.dll")),
            "缺少真实内置播放器组件。");
        var token = TestContext.Current.CancellationToken;
        await using var origin = new RangeOrigin(compact: true);
        await using var main = await LibMpvEngine.CreateAsync(headless: true, enableAudio: false, cancellationToken: token);
        await using var decoder = main.CreatePreviewDecoder(new(origin.Address, new Dictionary<string, string>
        { ["X-Preview-Fixture"] = "range-test" }, 0));
        Color(await decoder.GetFrameAsync(TimeSpan.FromSeconds(1).Ticks, token), 2);
        var tail = origin.HoldNextRange(afterPrefix: true);
        try
        {
            var next = decoder.GetFrameAsync(TimeSpan.FromSeconds(30).Ticks, token);
            await tail.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Color(await next.WaitAsync(TimeSpan.FromSeconds(5), token), 0);
        }
        finally { tail.Resume.TrySetResult(); }
    }

    [Fact]
    public async Task ShortPartialResponsesStillReachTheFinalFrameAndSeekBackToTheBeginning()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "mpv", "libmpv-2.dll")),
            "缺少真实内置播放器组件。");
        var token = TestContext.Current.CancellationToken;
        await using var origin = new RangeOrigin(compact: true, maxRange: 8 * 1024);
        await using var main = await LibMpvEngine.CreateAsync(headless: true, enableAudio: false, cancellationToken: token);
        await using var decoder = main.CreatePreviewDecoder(new(origin.Address, new Dictionary<string, string>
        { ["X-Preview-Fixture"] = "range-test" }, 0));
        Color(await decoder.GetFrameAsync(TimeSpan.FromSeconds(1).Ticks, token), 2);
        Color(await decoder.GetFrameAsync(TimeSpan.FromSeconds(RangeOrigin.Duration).Ticks, token), 1);
        Color(await decoder.GetFrameAsync(0, token), 2);
    }

    [Fact]
    public async Task IndexedSeekDisplaysTheNewSceneBeforeTheRestOfTheRangeAndReusesItsKeyframe()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "mpv", "libmpv-2.dll")),
            "缺少真实内置播放器组件。");
        var token = TestContext.Current.CancellationToken;
        await using var origin = new RangeOrigin(movie: AssMatroskaFixture.IndexedScenes());
        await using var main = await LibMpvEngine.CreateAsync(headless: true, enableAudio: false, cancellationToken: token);
        await using var decoder = main.CreatePreviewDecoder(new(origin.Address, new Dictionary<string, string>
        { ["X-Preview-Fixture"] = "range-test" }, 0));
        Color(await decoder.GetFrameAsync(TimeSpan.FromSeconds(5).Ticks, token), 2);
        var gate = origin.HoldNextRange(afterPrefix: true);
        try
        {
            var next = decoder.GetFrameAsync(TimeSpan.FromSeconds(10).Ticks, token);
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Color(await next.WaitAsync(TimeSpan.FromSeconds(5), token), 0);
            // The server is still blocked; a different hover bucket in the same GOP needs no new read.
            Color(await decoder.GetFrameAsync(TimeSpan.FromSeconds(15).Ticks, token).WaitAsync(TimeSpan.FromSeconds(2), token), 0);
        }
        finally { gate.Resume.TrySetResult(); }
        Color(await decoder.GetFrameAsync(TimeSpan.FromSeconds(1).Ticks, token), 2);
    }

    [Fact]
    public async Task LargeIndexedKeyframeCompletesAcrossCappedRanges()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "mpv", "libmpv-2.dll")),
            "缺少真实内置播放器组件。");
        var token = TestContext.Current.CancellationToken;
        await using var origin = new RangeOrigin(movie: AssMatroskaFixture.IndexedScenes(large: true), maxRange: 256 * 1024);
        await using var main = await LibMpvEngine.CreateAsync(headless: true, enableAudio: false, cancellationToken: token);
        await using var decoder = main.CreatePreviewDecoder(new(origin.Address, new Dictionary<string, string>
        { ["X-Preview-Fixture"] = "range-test" }, 0));
        Color(await decoder.GetFrameAsync(TimeSpan.FromSeconds(12).Ticks, token), 0);
        Assert.True(origin.BytesSent < origin.Length / 2);
    }

    [Fact]
    public async Task LargeIndexCrossesCappedResponsesAndResolvesTheLastSceneWithoutReopening()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "mpv", "libmpv-2.dll")),
            "缺少真实内置播放器组件。");
        var token = TestContext.Current.CancellationToken;
        const int padding = 2 * 1024 * 1024 + 99;
        await using var origin = new RangeOrigin(movie: AssMatroskaFixture.IndexedScenes(cuePadding: padding), maxRange: 256 * 1024);
        await using var main = await LibMpvEngine.CreateAsync(headless: true, enableAudio: false, cancellationToken: token);
        await using var decoder = main.CreatePreviewDecoder(new(origin.Address, new Dictionary<string, string>
            { ["X-Preview-Fixture"] = "range-test" }, 0));
        var indexed = Assert.IsAssignableFrom<IIndexedPlaybackPreview>(decoder);
        await indexed.PrepareIndexAsync(token);
        Assert.True(indexed.HasIndex);
        var prepared = origin.BytesSent;
        Assert.InRange(prepared, padding, padding + 66 * 1024);
        const long second = TimeSpan.TicksPerSecond;
        Assert.Equal(10 * second, indexed.LookupFrame(12 * second).SampleTicks);
        var blue = await decoder.GetFrameAsync(12 * second, token);
        Color(blue, 0);
        Assert.Equal(10 * second, blue!.SampleTicks);
        Assert.Equal(10 * second, indexed.LookupFrame(19 * second).Frame!.SampleTicks);
        Assert.Null(indexed.LookupFrame(10 * second - 1).Frame);
        Assert.Same(blue, indexed.LookupFrame(10 * second).Frame);
        Assert.Same(blue, indexed.LookupFrame(19 * second).Frame);
        Assert.Null(indexed.LookupFrame(20 * second).Frame);
        var red = await decoder.GetFrameAsync(second, token);
        Color(red, 2);
        Assert.Same(red, indexed.LookupFrame(10 * second - 1).Frame);
        Assert.NotEqual(red!.SampleId, blue!.SampleId);
        Assert.True(origin.BytesSent - prepared <= 512 * 1024);
        var gate = origin.HoldNextRange();
        try
        {
            // 回到上一个场景但不是上一次的秒数，网络被阻塞时仍能立即取得正确画面。
            Color(await decoder.GetFrameAsync(TimeSpan.FromSeconds(14).Ticks, token).WaitAsync(TimeSpan.FromSeconds(2), token), 0);
            Assert.False(gate.Started.Task.IsCompleted);
        }
        finally { gate.Resume.TrySetResult(); }
    }

    [Fact]
    public async Task OversizedIndexDoesNotFetchOrAllocateTheDeclaredRemainder()
    {
        var token = TestContext.Current.CancellationToken;
        await using var origin = new RangeOrigin(movie: AssMatroskaFixture.IndexedScenes(cuePadding: 4 * 1024 * 1024), maxRange: 8192);
        await using var ranges = new PreviewRanges(new(origin.Address, new Dictionary<string, string> { ["X-Preview-Fixture"] = "range-test" }, 0));
        ranges.BeginRequest();
        await ranges.ReadHeaderAsync(token);
        Assert.Null(await MatroskaPreviewIndex.TryOpenAsync(ranges, token));
        Assert.True(origin.BytesSent <= 2 * 8192);
    }

    [Fact]
    public async Task WrongIndexOffsetCannotReturnAPreviousSceneAsTheRequestedKeyframe()
    {
        var token = TestContext.Current.CancellationToken;
        await using var origin = new RangeOrigin(movie: AssMatroskaFixture.IndexedScenes(mismatchedCue: true));
        await using var ranges = new PreviewRanges(new(origin.Address, new Dictionary<string, string> { ["X-Preview-Fixture"] = "range-test" }, 0));
        ranges.BeginRequest();
        await ranges.ReadHeaderAsync(token);
        var index = Assert.IsType<MatroskaPreviewIndex>(await MatroskaPreviewIndex.TryOpenAsync(ranges, token));
        Assert.False((await index.ReadFrameAsync(ranges, index.At(0), token)).IsEmpty);
        Assert.True((await index.ReadFrameAsync(ranges, index.At(TimeSpan.FromSeconds(10).Ticks), token)).IsEmpty);
    }

    private static void Color(PlaybackPreviewFrame? maybeFrame, int dominant)
    {
        var frame = Assert.IsType<PlaybackPreviewFrame>(maybeFrame);
        // Coded 32:9, 1:2 pixels => 16:9 display. Check corners as well as center (not a letterboxed rendering).
        Assert.Equal(320, frame.Width);
        Assert.Equal(180, frame.Height);
        var pixels = frame.Pixels.Span;
        Assert.Equal(frame.Width * frame.Height * 4, pixels.Length);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] != 255 || pixels[i + dominant] < 170 ||
                pixels[i + ((dominant + 1) % 3)] > 70 || pixels[i + ((dominant + 2) % 3)] > 70)
                Assert.Fail("预览不是所请求场景的不透明像素。");
        }
    }

    // Virtual finite Y4M movie; synthesize only each requested slice, no encoders or media files.
    private sealed class RangeOrigin : IAsyncDisposable
    {
        internal const int Duration = 40;
        private const int Frames = Duration * 4;
        private readonly bool compact;
        private readonly byte[]? movie;
        private readonly int maxRange;
        private int Luma => compact ? 128 * 36 : 640 * 180;
        private int Block => 6 + Luma + Luma / 2;
        private ReadOnlySpan<byte> Header => compact ? "YUV4MPEG2 W128 H36 F4:1 Ip A1:2 C420jpeg\n"u8 : "YUV4MPEG2 W640 H180 F4:1 Ip A1:2 C420jpeg\n"u8;
        internal int Length => movie?.Length ?? Header.Length + Frames * Block;
        internal sealed class Gate(bool afterPrefix)
        {
            public bool AfterPrefix { get; } = afterPrefix;
            public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        private Gate? gate;
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stopping = new();
        private readonly Task serving;
        private long bytesSent;
        internal Uri Address { get; }
        internal long BytesSent => Interlocked.Read(ref bytesSent);
        internal Gate HoldNextRange(bool afterPrefix = false)
        {
            var next = new Gate(afterPrefix);
            Assert.Null(Interlocked.Exchange(ref gate, next));
            return next;
        }

        internal RangeOrigin(bool compact = false, int maxRange = int.MaxValue, byte[]? movie = null)
        {
            this.movie = movie;
            this.compact = compact;
            this.maxRange = maxRange;
            listener.Start();
            Address = new UriBuilder("http", IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port, "clip").Uri;
            serving = ServeAsync(stopping.Token);
        }

        private async Task ServeAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    Assert.Equal("GET /clip HTTP/1.1", await reader.ReadLineAsync(token));
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                    {
                        var colon = line.IndexOf(':');
                        headers[line[..colon]] = line[(colon + 1)..].Trim();
                    }
                    Assert.True(headers.GetValueOrDefault("X-Preview-Fixture") == "range-test");
                    var range = Assert.Single(RangeHeaderValue.Parse(headers["Range"]).Ranges);
                    var start = checked((int)range.From!.Value);
                    var end = checked((int)Math.Min(Length - 1, range.To!.Value));
                    Assert.InRange(end - start + 1, 1, 1024 * 1024);
                    end = (int)Math.Min(end, (long)start + maxRange - 1);
                    var held = Interlocked.Exchange(ref gate, null);
                    if (held is { AfterPrefix: false })
                    {
                        held.Started.TrySetResult();
                        await held.Resume.Task.WaitAsync(token);
                    }
                    ReadOnlyMemory<byte> bytes = movie is null ? Slice(start, end) : movie.AsMemory(start, end - start + 1);
                    var response = string.Create(CultureInfo.InvariantCulture, $"HTTP/1.1 206 Partial Content\r\nContent-Length: {bytes.Length}\r\nContent-Range: bytes {start}-{end}/{Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
                    if (held is { AfterPrefix: true })
                    {
                        // 只送出目标场景所在的前段；客户端若等待整个响应，预览就无法完成。
                        const int prefix = 80 * 1024;
                        Assert.True(bytes.Length > prefix);
                        await stream.WriteAsync(bytes[..prefix], token);
                        held.Started.TrySetResult();
                        await held.Resume.Task.WaitAsync(token);
                        continue;
                    }
                    await stream.WriteAsync(bytes, token);
                    Interlocked.Add(ref bytesSent, bytes.Length);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private byte[] Slice(int start, int end)
        {
            var bytes = new byte[end - start + 1];
            var output = bytes.AsSpan();
            for (var p = start; !output.IsEmpty;)
            {
                int n;
                if (p < Header.Length)
                {
                    n = Math.Min(Header.Length - p, output.Length);
                    Header.Slice(p, n).CopyTo(output);
                }
                else
                {
                    var frame = Math.DivRem(p - Header.Length, Block, out var offset);
                    if (offset < 6)
                    {
                        n = Math.Min(6 - offset, output.Length);
                        "FRAME\n"u8.Slice(offset, n).CopyTo(output);
                    }
                    else
                    {
                        var plane = offset < 6 + Luma ? 0 : offset < 6 + Luma + Luma / 4 ? 1 : 2;
                        n = Math.Min((plane == 0 ? 6 + Luma : plane == 1 ? 6 + Luma + Luma / 4 : Block) - offset, output.Length);
                        ReadOnlySpan<byte> color = frame == Frames - 1 ? [145, 54, 34] : frame < Frames / 2 ? [81, 90, 240] : [41, 240, 110];
                        output[..n].Fill(color[plane]);
                    }
                }
                p += n;
                output = output[n..];
            }
            return bytes;
        }

        public async ValueTask DisposeAsync()
        {
            await stopping.CancelAsync();
            try { await serving; }
            finally { listener.Stop(); stopping.Dispose(); }
        }
    }
}
