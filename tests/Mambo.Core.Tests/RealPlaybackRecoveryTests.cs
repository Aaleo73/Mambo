using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class RealPlaybackSessionTests
{
    [Fact]
    public async Task VideoBindingFailureStopsOnceAndRetryIgnoresStaleNotifications()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 2);
        var session = await harness.StartPlayingAsync();
        var old = harness.Engine;
        await UntilAsync(() => old.Loads.Count == 2);
        old.Emit(new EngineEvent.PropertyChanged(EngineProperty.TimePosition, new MpvValue.Number(42)));
        await UntilAsync(() => session.Snapshot.PositionTicks == TimeSpan.FromSeconds(42).Ticks);
        const int failure = unchecked((int)0x80004005);
        session.ReportVideoBindingFailure(old, failure, static () => true);
        session.ReportVideoBindingFailure(old, failure, static () => true);
        await UntilAsync(() => old.Commands.Any(c => c[0] == "stop") && harness.Reports.Any(r => r.Kind == "Stopped"));
        old.Emit(new EngineEvent.PropertyChanged(EngineProperty.TimePosition, new MpvValue.Number(0)));
        await UntilAsync(() => old.Events.Count == 0);
        Assert.Equal(PlayerPhase.Failed, session.Snapshot.Phase);
        Assert.True(session.Snapshot.Error?.Retryable);
        Assert.Single(harness.Diagnostics, e => e.Stage == "playback.video.bind");
        await session.RetryAsync(token);
        await UntilAsync(() => harness.Engines.Count == 2 && !harness.Engine.Loads.IsEmpty);
        Assert.Equal(TimeSpan.FromSeconds(42).Ticks, harness.Preparer.Starts.Last());
        await harness.ConfirmAsync(session);
        Assert.True(old.Disposed);
        Assert.Single(old.Commands, c => c[0] == "stop");
        Assert.Single(harness.Reports, r => r.Kind == "Stopped");
        session.ReportVideoBindingFailure(old, failure, static () => true);
        session.ReportVideoBindingFailure(harness.Engine, failure, static () => false);
        await session.SetVolumeAsync(35, token);
        Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
        Assert.Null(session.Snapshot.Error);
    }

    [Fact]
    public async Task VideoBindingFailureCleansUpUnconfirmedTranscode()
    {
        await using var harness = new Harness();
        harness.Preparer.SetTranscode("entry-0");
        var session = await harness.StartAsync();
        session.ReportVideoBindingFailure(harness.Engine, -1, static () => true);
        await UntilAsync(() => session.Snapshot.Phase == PlayerPhase.Failed);
        await session.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Single(harness.Cleanups);
        Assert.Empty(harness.Reports);
    }

    [Theory]
    [InlineData(PlaybackEndReason.Logout)]
    [InlineData(PlaybackEndReason.AppShutdown)]
    [InlineData(PlaybackEndReason.Replaced)]
    public async Task UnavailableOutboxExposesProgressFailureWithoutBlockingClose(PlaybackEndReason reason)
    {
        await using var harness = new Harness(blockedOutbox: true);
        Assert.NotNull(harness.Outbox.StartupWarning);
        harness.Preparer.SetTranscode("entry-0");
        var session = await harness.StartPlayingAsync();
        await session.CloseAsync(reason, TestContext.Current.CancellationToken);
        Assert.Equal(PlayerPhase.Closed, session.Snapshot.Phase);
        Assert.Equal(harness.Outbox.StartupWarning, session.Snapshot.Error);
        Assert.Null(harness.Coordinator.Current);
        Assert.True(harness.Engine.Disposed);
        Assert.Single(harness.Cleanups);
        Assert.DoesNotContain(harness.Reports, report => report.Kind == "Stopped");
    }

    [Theory]
    [InlineData(0.1)]
    [InlineData(5.0)]
    public async Task ExternalSpeedOutsideMenuRangeIsReportedOnClose(double speed)
    {
        await using var harness = new Harness(engineKind: EngineKind.External);
        var session = await harness.StartPlayingAsync();
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.Speed, new MpvValue.Number(speed)));
        await UntilAsync(() => session.Snapshot.PlaybackRate == speed);
        await session.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(speed, Assert.Single(harness.Reports, report => report.Kind == "Stopped").Number("PlaybackRate"));
        Assert.Empty(harness.Outbox.Snapshot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSelectionPreservesCurrentEpisodeAndNextInPlaylist(bool ended)
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 3);
        var target = harness.Preparer.Hold("entry-2");
        var session = await harness.StartPlayingAsync();
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        var initial = session.Snapshot.EntryGeneration;
        var skipped = false;
        harness.Coordinator.EntrySkipped += (_, _) => skipped = true;
        await session.SelectEntryAsync("entry-2", token);
        Assert.Equal(PlayerPhase.Interstitial, session.Snapshot.Phase);
        if (ended)
        {
            harness.Engine.Emit(new EngineEvent.EndFile(harness.Engine.ActiveId, EngineEndReason.Eof, 0));
            await UntilAsync(() => harness.Reports.Any(report => report.Kind == "Stopped"));
        }
        else
        {
            EmitTracks(harness.Engine, SubtitleTrack(1, "zh", "迟到字幕", "subrip"));
            await UntilAsync(() => session.Snapshot.SubtitleTracks.Length == 1);
        }
        target.SetException(new InvalidOperationException());
        await UntilAsync(() => { harness.Scheduler.Drain(); return skipped; });
        // 等待失败处理所在的会话命令完成，再检查最终状态。
        await session.SetVolumeAsync(60, token);
        Assert.Equal(initial, session.Snapshot.EntryGeneration);
        Assert.Equal(0, session.Snapshot.CurrentEntryIndex);
        Assert.Null(session.Snapshot.Error);
        if (ended)
        {
            Assert.Equal(PlayerPhase.Interstitial, session.Snapshot.Phase);
            harness.Engine.Emit(new EngineEvent.StartFile(harness.Engine.Loads.Last().Id));
        }
        else
        {
            Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
            await UntilAsync(() => session.Snapshot.SelectedSubtitleTrackId == "1");
            await session.TogglePauseAsync(token);
            Assert.True(session.Snapshot.IsPaused);
            await session.NextAsync(token);
            Assert.Contains(harness.Engine.Commands, command => command[0] == "playlist-next");
        }
        await UntilAsync(() => session.Snapshot.CurrentEntryIndex == 1);
        await harness.ConfirmAsync(session);
        Assert.Equal(1, harness.Preparer.Count("entry-1"));
        Assert.Equal(2, harness.Engine.Loads.Count);
    }

    [Fact]
    public async Task FailedSelectionRestartsInterruptedPrefetchWithoutSkippingToAnUnrequestedEpisode()
    {
        await using var harness = new Harness(entryCount: 4);
        var prefetch = harness.Preparer.Hold("entry-1");
        var target = harness.Preparer.Hold("entry-2");
        var session = await harness.StartPlayingAsync();
        await UntilAsync(() => harness.Preparer.Count("entry-1") == 1);
        await session.SelectEntryAsync("entry-2", TestContext.Current.CancellationToken);
        target.SetException(new InvalidOperationException());
        await UntilAsync(() => harness.Preparer.Count("entry-1") == 2 || harness.Preparer.Count("entry-3") != 0);
        Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
        Assert.Equal(0, harness.Preparer.Count("entry-3"));
        prefetch.SetResult();
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        var next = harness.Engine.Loads.Last();
        Assert.Equal("entry-1", next.ItemId);
        Assert.Equal(LoadMode.Append, next.Mode);
    }

    [Fact]
    public async Task LastEpisodeEofDuringReplacementDoesNotCloseTheSelectedEpisode()
    {
        await using var harness = new Harness(entryCount: 2);
        var token = TestContext.Current.CancellationToken;
        var session = await harness.StartPlayingAsync();
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        await session.NextAsync(token);
        await UntilAsync(() => session.Snapshot.CurrentEntryIndex == 1);
        await harness.ConfirmAsync(session);

        harness.Engine.AutoStartOnReplace = false;
        await session.PreviousAsync(token);
        await UntilAsync(() => harness.Engine.Loads.Count == 3);
        harness.Engine.Emit(new EngineEvent.EndFile(harness.Engine.ActiveId, EngineEndReason.Eof, 0));
        harness.Engine.Emit(new EngineEvent.StartFile(harness.Engine.Loads.Last().Id));
        await UntilAsync(() => session.Snapshot.CurrentEntryIndex == 0 ||
            session.Snapshot.Phase is PlayerPhase.Closing or PlayerPhase.Closed);
        Assert.Equal(0, session.Snapshot.CurrentEntryIndex);
        await harness.ConfirmAsync(session);
    }
}
