using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class RealPlaybackSessionTests
{
    [Theory]
    [InlineData(-1, 30)]
    [InlineData(31, 31)]
    [InlineData(179, 179)]
    public async Task SeekReportsOnlyObservedPositionsEvenWhenClosedImmediately(int sample, int expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = new Harness();
        var session = await harness.StartPlayingAsync();
        EmitPosition(harness, 30);
        await UntilAsync(() => session.Snapshot.PositionTicks == TimeSpan.FromSeconds(30).Ticks);
        await session.SeekAsync(TimeSpan.FromSeconds(180), ct);
        await UntilAsync(() => harness.Reports.Any(r => r.Kind == "Progress"));
        Assert.Equal(TimeSpan.FromSeconds(30).Ticks, harness.Reports.First(r => r.Kind == "Progress").Integer("PositionTicks"));
        if (sample >= 0)
        {
            EmitPosition(harness, sample);
            await UntilAsync(() => session.Snapshot.PositionTicks == TimeSpan.FromSeconds(sample).Ticks);
        }
        if (sample == 179)
            await UntilAsync(() => harness.Reports.Any(r => r.Kind == "Progress" && r.Integer("PositionTicks") == TimeSpan.FromSeconds(sample).Ticks));
        await session.CloseAsync(ct);
        Assert.DoesNotContain(harness.Reports, r => r.Integer("PositionTicks") == TimeSpan.FromSeconds(180).Ticks);
        var stopped = Assert.Single(harness.Reports, r => r.Kind == "Stopped");
        Assert.Equal(TimeSpan.FromSeconds(expected).Ticks, stopped.Integer("PositionTicks"));
        Assert.False(stopped.Boolean("CanSeek"));
    }

    [Fact]
    public async Task ProvisionalTimeDuringSeekNeverReachesPeriodicPauseOrStopReports()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = new Harness();
        var session = await harness.StartPlayingAsync();
        EmitPosition(harness, 30);
        await UntilAsync(() => session.Snapshot.PositionTicks == TimeSpan.FromSeconds(30).Ticks);
        await session.SeekAsync(TimeSpan.FromSeconds(180), ct);
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.Seeking, new MpvValue.Flag(true)));
        EmitPosition(harness, 180);
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.PausedForCache, new MpvValue.Flag(true)));
        await UntilAsync(() => session.Snapshot.IsBuffering);
        await session.TogglePauseAsync(ct);
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await UntilAsync(() => !session.Snapshot.IsSeeking && harness.Reports.Count(r => r.Kind == "Progress") == 3);
        EmitPosition(harness, 180);
        harness.Engine.Emit(new EngineEvent.PlaybackRestart());
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.PausedForCache, new MpvValue.Flag(false)));
        await UntilAsync(() => !session.Snapshot.IsBuffering);
        await session.CloseAsync(ct);
        Assert.Single(harness.Reports, r => r.Kind == "Stopped");
        Assert.All(harness.Reports.Where(r => r.Kind != "Playing"),
            r => Assert.Equal(TimeSpan.FromSeconds(30).Ticks, r.Integer("PositionTicks")));
    }

    [Fact]
    public async Task SlowSeekReportsTheLatePositionAfterUiTimeout()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = new Harness();
        var session = await harness.StartPlayingAsync();
        await session.SeekAsync(TimeSpan.FromSeconds(180), ct);
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.Seeking, new MpvValue.Flag(true)));
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.PausedForCache, new MpvValue.Flag(true)));
        await UntilAsync(() => session.Snapshot.IsBuffering);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        await UntilAsync(() => !session.Snapshot.IsSeeking);
        EmitPosition(harness, 180);
        harness.Engine.Emit(new EngineEvent.PlaybackRestart());
        EmitPosition(harness, 178.5);
        await UntilAsync(() => harness.Reports.Count(r => r.Kind == "Progress") == 2);
        await session.CloseAsync(ct);
        Assert.Equal([0L, TimeSpan.FromSeconds(178.5).Ticks],
            harness.Reports.Where(r => r.Kind == "Progress").Select(r => r.Integer("PositionTicks")));
        Assert.Equal(TimeSpan.FromSeconds(178.5).Ticks, Assert.Single(harness.Reports, r => r.Kind == "Stopped").Integer("PositionTicks"));
    }

    [Fact]
    public async Task LastSeekWinsAndAnOldTimeoutOrRestartCannotConfirmIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = new Harness();
        var session = await harness.StartPlayingAsync();
        await session.SeekAsync(TimeSpan.FromSeconds(100), ct);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await session.SeekAsync(TimeSpan.FromSeconds(105), ct);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(300));
        harness.Engine.Emit(new EngineEvent.PlaybackRestart());
        EmitPosition(harness, 100);
        await UntilAsync(() => session.Snapshot.PositionTicks == TimeSpan.FromSeconds(100).Ticks);
        Assert.True(session.Snapshot.IsSeeking);
        EmitPosition(harness, 105);
        await UntilAsync(() => !session.Snapshot.IsSeeking && harness.Reports.Count(r => r.Kind == "Progress") == 3);
        await session.CloseAsync(ct);
        Assert.Equal([0L, 0L, TimeSpan.FromSeconds(105).Ticks],
            harness.Reports.Where(r => r.Kind == "Progress").Select(r => r.Integer("PositionTicks")));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task SeekCapabilityIsPerEntryAndDoesNotBlockCacheHits(bool seekable, bool partial, bool expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 2);
        var session = await harness.StartAsync();
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.Seekable, new MpvValue.Flag(seekable)));
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.PartiallySeekable, new MpvValue.Flag(partial)));
        await harness.ConfirmAsync(session);
        var generation = session.Snapshot.EntryGeneration;
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        await session.SeekAsync(TimeSpan.FromSeconds(10), generation, ct);
        EmitPosition(harness, 10);
        await UntilAsync(() => !session.Snapshot.IsSeeking && harness.Reports.Count(r => r.Kind == "Progress") == 2);
        await session.SeekAsync(TimeSpan.FromSeconds(100), generation, ct);
        await session.NextAsync(ct);
        await UntilAsync(() => session.Snapshot.EntryGeneration != generation);
        await harness.ConfirmAsync(session);
        await Assert.ThrowsAsync<AppException>(() => session.SeekAsync(TimeSpan.FromSeconds(105), generation, ct));
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        await UntilAsync(() => harness.Reports.Count(r => r.Kind == "Playing") == 2);
        await session.CloseAsync(ct);
        Assert.Equal(2, harness.Engine.Commands.Count(c => c[0] == "seek"));
        var first = harness.Reports.Where(r => r.Text("ItemId") == "entry-0").ToArray();
        Assert.All(first, r => Assert.Equal(expected, r.Boolean("CanSeek")));
        Assert.Equal(TimeSpan.FromSeconds(10).Ticks, Assert.Single(first, r => r.Kind == "Stopped").Integer("PositionTicks"));
        var next = harness.Reports.Where(r => r.Text("ItemId") == "entry-1").ToArray();
        Assert.Equal(2, next.Length);
        Assert.All(next, r => { Assert.False(r.Boolean("CanSeek")); Assert.Equal(0, r.Integer("PositionTicks")); });
    }

    private static void EmitPosition(Harness harness, double seconds) =>
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.TimePosition, new MpvValue.Number(seconds)));
}
