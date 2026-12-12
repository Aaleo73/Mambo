using System.Collections.Concurrent;
using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class RealPlaybackSessionTests
{
    [Fact]
    public async Task WithoutServerImagesHoverUsesCurrentSourceOnlyAndDoesNotSeekOrReportProgress()
    {
        await using var harness = new Harness(entryCount: 2);
        var token = TestContext.Current.CancellationToken;
        var session = await harness.StartAsync();
        var sourcePaths = new ConcurrentQueue<string>();
        var decoder = new FrameDecoder((ticks, _) => Task.FromResult(SampleFrame(ticks)));
        harness.Engine.PreviewFactory = source => { sourcePaths.Enqueue(source.Address.AbsolutePath); return decoder; };
        await harness.ConfirmAsync(session);
        await UntilAsync(() => harness.Engine.Loads.Count == 2 && harness.Reports.Any(r => r.Kind == "Playing"));
        var before = session.Snapshot;
        Assert.True(session.CanPreviewFrames(before.EntryGeneration));
        Assert.Empty(sourcePaths);
        Assert.Empty(before.Timeline.Thumbnails);
        Assert.Empty(before.Timeline.Chapters);
        var first = await session.GetFrameAsync(before.EntryGeneration, TimeSpan.TicksPerSecond, token);
        var second = await session.GetFrameAsync(before.EntryGeneration, 8 * TimeSpan.TicksPerSecond, token);
        Assert.Equal(1, first!.Pixels.Span[0]);
        Assert.Equal(8, second!.Pixels.Span[0]);
        Assert.Equal("/Videos/entry-0/candidate/0", Assert.Single(sourcePaths));
        Assert.Equal(before.PositionTicks, session.Snapshot.PositionTicks);
        Assert.Equal(before.IsPaused, session.Snapshot.IsPaused);
        Assert.DoesNotContain(harness.Engine.Commands, command => command[0] == "seek");
        await session.CloseAsync(token);
        Assert.True(decoder.Disposed);
        Assert.DoesNotContain(harness.Reports, report => report.Kind == "Progress");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingThumbnailsPrepareOneSharedIndexButReadOnlyTheLatestHoveredScene(bool missingEndpoint)
    {
        await using var harness = new Harness();
        var token = TestContext.Current.CancellationToken;
        harness.Preparer.Container = "mkv";
        if (!missingEndpoint) harness.TimelineResponse = (_, _) => Task.FromResult(TimelineJson("""{"Thumbnails":[]}"""));
        var session = await harness.StartAsync();
        var requested = new ConcurrentQueue<long>();
        var decoder = new IndexedDecoder((ticks, _) => { requested.Enqueue(ticks); return Task.FromResult(SampleFrame(ticks)); });
        harness.Engine.PreviewFactory = _ => decoder;
        await harness.ConfirmAsync(session);
        await decoder.Preparing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Empty(requested);
        var generation = session.Snapshot.EntryGeneration;
        var first = session.GetFrameAsync(generation, TimeSpan.TicksPerSecond, token);
        var latest = session.GetFrameAsync(generation, 7 * TimeSpan.TicksPerSecond, token);
        Assert.Null(await first.WaitAsync(TimeSpan.FromSeconds(5), token));
        decoder.Release.SetResult();
        Assert.Equal(7, (await latest)!.Pixels.Span[0]);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(9, (await session.GetFrameAsync(generation, 9 * TimeSpan.TicksPerSecond, token))!.Pixels.Span[0]);
        Assert.Equal([7 * TimeSpan.TicksPerSecond, 9 * TimeSpan.TicksPerSecond], requested);
        Assert.DoesNotContain(harness.Engine.Commands, command => command[0] == "seek");
        await session.CloseAsync(token);
        Assert.True(decoder.Disposed);
    }

    [Fact]
    public async Task CachedFrameBypassesBlockedDecoderAndCannotSurviveEntryChange()
    {
        await using var harness = new Harness(entryCount: 2);
        harness.Preparer.Container = "mkv";
        var token = TestContext.Current.CancellationToken;
        var session = await harness.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decoder = new IndexedDecoder(async (ticks, ct) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return SampleFrame(ticks);
        });
        harness.Engine.PreviewFactory = _ => decoder;
        decoder.Release.SetResult();
        await harness.ConfirmAsync(session);
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        long generation = session.Snapshot.EntryGeneration;
        var blocked = session.GetFrameAsync(generation, 15 * TimeSpan.TicksPerSecond, token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        var cached = new PlaybackPreviewFrame(1, 1, new byte[] { 17, 0, 0, 255 }) { SampleId = 0 };
        decoder.FirstScene = cached;
        Assert.Same(cached, session.LookupFrame(generation, TimeSpan.TicksPerSecond).Frame);
        var back = session.GetFrameAsync(generation, 2 * TimeSpan.TicksPerSecond, token);
        Assert.True(back.IsCompletedSuccessfully);
        Assert.Same(cached, await back);
        Assert.False(blocked.IsCompleted);
        await session.NextAsync(token);
        await UntilAsync(() => session.Snapshot.EntryGeneration != generation);
        Assert.Null(await blocked);
        Assert.Null(session.LookupFrame(generation, 0).Frame);
        Assert.Null(session.LookupFrame(session.Snapshot.EntryGeneration, 0).Frame);
    }

    [Fact]
    public async Task AvailableThumbnailsDoNotPreloadVideoAndEntryChangeCancelsIndexPreparation()
    {
        await using var harness = new Harness(entryCount: 2);
        var token = TestContext.Current.CancellationToken;
        harness.Preparer.Container = "mkv";
        harness.TimelineResponse = (_, _) => Task.FromResult(TimelineJson("""{"Thumbnails":[{"PositionTicks":0}]}"""));
        var session = await harness.StartAsync();
        var decoder = new IndexedDecoder((ticks, _) => Task.FromResult(SampleFrame(ticks)));
        harness.Engine.PreviewFactory = _ => decoder;
        await harness.ConfirmAsync(session);
        await UntilAsync(() => !session.Snapshot.Timeline.Thumbnails.IsEmpty && harness.Engine.Loads.Count == 2);
        Assert.False(decoder.Preparing.Task.IsCompleted);
        var waiting = session.GetFrameAsync(session.Snapshot.EntryGeneration, 0, token);
        var preparation = await decoder.Preparing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var generation = session.Snapshot.EntryGeneration;
        await session.NextAsync(token);
        await UntilAsync(() => decoder.Disposed && session.Snapshot.EntryGeneration != generation);
        Assert.True(preparation.IsCancellationRequested);
        Assert.Null(await waiting);
        await harness.ConfirmAsync(session);
        Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
    }

    [Fact]
    public async Task SlowPreviewDropsIntermediateRequestsAndCannotBlockNextOrPaintOldEpisode()
    {
        await using var harness = new Harness(entryCount: 2);
        var token = TestContext.Current.CancellationToken;
        var session = await harness.StartAsync();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new FrameDecoder(async (ticks, ct) =>
        {
            entered.SetResult(ct);
            await release.Task.WaitAsync(token);
            return SampleFrame(ticks);
        });
        var next = new FrameDecoder((ticks, _) => Task.FromResult(SampleFrame(ticks)));
        harness.Engine.PreviewFactory = source => source.Address.AbsolutePath.Contains("entry-0", StringComparison.Ordinal) ? old : next;
        await harness.ConfirmAsync(session);
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        var generation = session.Snapshot.EntryGeneration;
        var first = session.GetFrameAsync(generation, 0, token);
        try
        {
            var read = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var skipped = session.GetFrameAsync(generation, 1, token);
            var queued = session.GetFrameAsync(generation, 2, token);
            Assert.Null(await skipped.WaitAsync(TimeSpan.FromSeconds(5), token));
            await session.NextAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
            await UntilAsync(() => session.Snapshot.EntryGeneration != generation);
            Assert.True(read.IsCancellationRequested);
            await harness.ConfirmAsync(session);
            Assert.False(session.CanPreviewFrames(generation));
            Assert.True(session.CanPreviewFrames(session.Snapshot.EntryGeneration));
            Assert.Null(await session.GetFrameAsync(generation, 0, token));
            var current = await session.GetFrameAsync(session.Snapshot.EntryGeneration, 3 * TimeSpan.TicksPerSecond, token);
            Assert.Equal(3, current!.Pixels.Span[0]);
            release.SetResult();
            Assert.Null(await first);
            Assert.Null(await queued);
            await UntilAsync(() => old.Disposed);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task FrameFailureAndCancelledHoverLeavePlaybackAndSubsequentPreviewUsable()
    {
        await using var harness = new Harness();
        var token = TestContext.Current.CancellationToken;
        var session = await harness.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decoder = new FrameDecoder(async (ticks, ct) =>
        {
            if (ticks == 0) throw new IOException();
            if (ticks == 1) { entered.SetResult(); await Task.Delay(Timeout.Infinite, ct); }
            return SampleFrame(ticks);
        });
        harness.Engine.PreviewFactory = _ => decoder;
        await harness.ConfirmAsync(session);
        var generation = session.Snapshot.EntryGeneration;
        Assert.Null(await session.GetFrameAsync(generation, 0, token));
        using var hover = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = session.GetFrameAsync(generation, 1, hover.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        hover.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var result = await session.GetFrameAsync(generation, 6 * TimeSpan.TicksPerSecond, token);
        Assert.Equal(6, result!.Pixels.Span[0]);
        Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
        await UntilAsync(() => { harness.Clock.Advance(TimeSpan.FromSeconds(25)); return decoder.Disposed; });
        Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
    }

    [Theory]
    [InlineData(EngineKind.External)]
    [InlineData(EngineKind.Embedded)]
    public async Task ExternalOrTranscodedPlaybackDoesNotReopenTheVideoForHover(EngineKind kind)
    {
        await using var harness = new Harness(engineKind: kind);
        harness.Preparer.Container = "mkv";
        if (kind == EngineKind.Embedded) harness.Preparer.SetTranscode("entry-0");
        var session = await harness.StartAsync();
        var created = false;
        harness.Engine.PreviewFactory = _ => { created = true; return new FrameDecoder((ticks, _) => Task.FromResult(SampleFrame(ticks))); };
        await harness.ConfirmAsync(session);
        Assert.False(session.CanPreviewFrames(session.Snapshot.EntryGeneration));
        Assert.Null(await session.GetFrameAsync(session.Snapshot.EntryGeneration, 0, TestContext.Current.CancellationToken));
        Assert.False(created);
    }

    private static PlaybackPreviewFrame SampleFrame(long ticks) => new(1, 1, new byte[] { (byte)(ticks / TimeSpan.TicksPerSecond), 0, 0, 255 });

    private sealed class IndexedDecoder(Func<long, CancellationToken, Task<PlaybackPreviewFrame>> read) : FrameDecoder(read), IIndexedPlaybackPreview
    {
        public TaskCompletionSource<CancellationToken> Preparing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasIndex { get; private set; }
        public PlaybackPreviewFrame? FirstScene { get; set; }
        public PlaybackPreviewLookup LookupFrame(long positionTicks) =>
            positionTicks < 5 * TimeSpan.TicksPerSecond ? new(0, FirstScene) : default;

        public async Task PrepareIndexAsync(CancellationToken cancellationToken)
        {
            Preparing.SetResult(cancellationToken);
            await Release.Task.WaitAsync(cancellationToken);
            HasIndex = true;
        }
    }

    private class FrameDecoder(Func<long, CancellationToken, Task<PlaybackPreviewFrame>> read) : IPlaybackPreviewDecoder
    {
        public volatile bool Disposed;
        public async Task<PlaybackPreviewFrame?> GetFrameAsync(long positionTicks, CancellationToken cancellationToken) =>
            await read(positionTicks, cancellationToken);
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
