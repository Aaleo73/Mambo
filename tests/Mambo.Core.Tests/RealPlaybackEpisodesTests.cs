using System.Net;
using CommunityToolkit.Mvvm.Messaging;
using Mambo.Core.Contracts;
using Mambo.Core.Networking;
using Mambo.Core.Playback;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class RealPlaybackSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpNextAndNaturalAdvanceUseTheSameTargetAfterSkippedPreload(bool playNow)
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 4);
        var unavailable = harness.Preparer.Hold("entry-1");
        var session = await harness.StartPlayingAsync();
        Assert.Equal("entry-1", session.Snapshot.NextEntry?.ItemId);
        unavailable.SetException(new InvalidOperationException());
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        var queued = harness.Engine.Loads.Last();
        Assert.Equal(LoadMode.Append, queued.Mode);
        Assert.Equal("entry-2", queued.ItemId);
        Assert.Equal(queued.ItemId, session.Snapshot.NextEntry?.ItemId);
        if (playNow)
            await session.NextAsync(session.Snapshot.EntryGeneration, token);
        else
        {
            harness.Engine.Emit(new EngineEvent.EndFile(harness.Engine.ActiveId, EngineEndReason.Eof, 0));
            harness.Engine.Emit(new EngineEvent.StartFile(queued.Id));
        }
        await UntilAsync(() => session.Snapshot.CurrentEntryIndex == 2);
        await harness.ConfirmAsync(session);
        Assert.Equal(1, harness.Preparer.Count("entry-1"));
        Assert.Equal(1, harness.Preparer.Count("entry-2"));
        Assert.Equal("entry-3", session.Snapshot.NextEntry?.ItemId);
        Assert.Equal(4, session.Snapshot.Entries.Length);
    }

    [Fact]
    public async Task EofWhilePreparingSkippedTargetDoesNotRestartUnavailableEpisode()
    {
        await using var harness = new Harness(entryCount: 3);
        var unavailable = harness.Preparer.Hold("entry-1");
        var next = harness.Preparer.Hold("entry-2");
        var session = await harness.StartPlayingAsync();
        unavailable.SetException(new InvalidOperationException());
        await UntilAsync(() => harness.Preparer.Count("entry-2") == 1);
        Assert.Equal("entry-2", session.Snapshot.NextEntry?.ItemId);
        harness.Engine.Emit(new EngineEvent.EndFile(harness.Engine.ActiveId, EngineEndReason.Eof, 0));
        await UntilAsync(() => session.Snapshot.Phase == PlayerPhase.Interstitial);
        next.SetResult();
        await UntilAsync(() => session.Snapshot.CurrentEntryIndex == 2);
        Assert.Equal(1, harness.Preparer.Count("entry-1"));
        Assert.Equal(1, harness.Preparer.Count("entry-2"));
        Assert.Null(session.Snapshot.NextEntry);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedManualSelectionAfterCancellationCannotRestartAutoAdvance(bool eofDuringSelection)
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 4);
        harness.Preparer.SetTranscode("entry-1");
        var target = harness.Preparer.Hold("entry-2");
        var session = await harness.StartPlayingAsync();
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        await session.CancelAutoAdvanceAsync(session.Snapshot.EntryGeneration, token);
        await session.SelectEntryAsync("entry-2", token);
        await UntilAsync(() => harness.Preparer.Count("entry-2") == 1);
        var eof = new EngineEvent.EndFile(harness.Engine.ActiveId, EngineEndReason.Eof, 0);
        if (eofDuringSelection)
        {
            harness.Engine.Emit(eof);
            await UntilAsync(() => harness.Reports.Any(report => report.Kind == "Stopped"));
        }
        target.SetException(new InvalidOperationException());
        if (!eofDuringSelection)
        {
            await UntilAsync(() => session.Snapshot.Phase == PlayerPhase.Playing);
            Assert.True(session.Snapshot.StopAfterCurrent);
            harness.Engine.Emit(eof);
        }
        await UntilAsync(() => session.Snapshot.Phase == PlayerPhase.Closed);
        Assert.Equal(1, harness.Preparer.Count("entry-1"));
        Assert.Equal(0, harness.Preparer.Count("entry-3"));
        Assert.Equal("session-entry-1", Assert.Single(harness.Cleanups));
        Assert.Equal("entry-0", Assert.Single(harness.Reports, report => report.Kind == "Stopped").Text("ItemId"));
    }

    [Fact]
    public async Task ClearRetainingTheNextEntryPreservesItsDelayedStartFile()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 2);
        using var api = new EmbyApi(Guid.NewGuid(), new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var engine = new AdvancedPlaylistEngine(harness.NetworkAndLoads);
        harness.Engines.Enqueue(engine);
        var reporter = new PlaybackReporter(harness.Account, api, harness.Outbox, harness.Scheduler,
            new WeakReferenceMessenger(), harness.Clock);
        await using var session = new PlaybackSession(new("entry-0"), harness.Account, harness.Preparer,
            _ => Task.FromResult<IPlayerEngine>(engine), reporter, harness.Scheduler, harness.Clock, 100,
            (_, _) => { }, (_, _) => { });
        session.Start();
        await UntilAsync(() => session.Snapshot.Phase == PlayerPhase.Opening && engine.ActiveId > 0);
        await harness.ConfirmAsync(session);
        await UntilAsync(() => engine.Loads.Count == 2);
        var next = engine.Loads.Last().Id;
        // mpv 已切换，END_FILE 和 START_FILE 仍停留在转发队列中。
        var error = await Assert.ThrowsAsync<AppException>(() => session.CancelAutoAdvanceAsync(session.Snapshot.EntryGeneration, token));
        Assert.Equal(ErrorCodes.PlaybackBusy, error.Error.Code);
        engine.Emit(new EngineEvent.EndFile(engine.ActiveId, EngineEndReason.Eof, 0));
        engine.Emit(new EngineEvent.StartFile(next));
        await UntilAsync(() => session.Snapshot.CurrentEntryIndex == 1);
        await harness.ConfirmAsync(session);
        Assert.False(session.Snapshot.StopAfterCurrent);
        Assert.DoesNotContain(engine.Commands, command => command[0] == "playlist-remove");
        await session.CloseAsync(token);
    }

    private sealed class AdvancedPlaylistEngine(System.Collections.Concurrent.ConcurrentQueue<string> operationOrder)
        : FakeEngine(operationOrder), IPlaylistEntryReader
    {
        public long? FirstPlaylistEntryId => Loads.Last().Id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelAutoAdvanceRetainsCurrentUntilEofAndDropsPreload(bool preparing)
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 2);
        var gate = preparing ? harness.Preparer.Hold("entry-1") : null;
        var session = await harness.StartPlayingAsync();
        await UntilAsync(() => preparing ? harness.Preparer.Count("entry-1") == 1 : harness.Engine.Loads.Count == 2);
        var generation = session.Snapshot.EntryGeneration;
        await session.CancelAutoAdvanceAsync(generation, token);
        await session.CancelAutoAdvanceAsync(generation, token);
        Assert.True(session.Snapshot.StopAfterCurrent);
        Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
        Assert.True(session.Snapshot.CanNext);
        Assert.Equal(preparing ? 0 : 1, harness.Engine.Commands.Count(c => c[0] == "playlist-clear"));
        gate?.TrySetResult();
        harness.Engine.Emit(new EngineEvent.EndFile(harness.Engine.Loads.First().Id, EngineEndReason.Eof, 0));
        await UntilAsync(() => session.Snapshot.Phase == PlayerPhase.Closed);
        Assert.Equal(preparing ? 1 : 2, harness.Engine.Loads.Count);
        Assert.Single(harness.Reports, report => report.Kind == "Stopped");
    }

    [Fact]
    public async Task CancelOnlyAppliesToCurrentEntryAndStillAllowsAnExplicitNext()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness(entryCount: 3);
        var session = await harness.StartPlayingAsync();
        await UntilAsync(() => harness.Engine.Loads.Count == 2);
        var generation = session.Snapshot.EntryGeneration;
        await session.CancelAutoAdvanceAsync(generation, token);
        await session.NextAsync(token);
        await UntilAsync(() => session.Snapshot.CurrentEntryIndex == 1);
        await harness.ConfirmAsync(session);
        await Assert.ThrowsAsync<AppException>(() => session.CancelAutoAdvanceAsync(generation, token));
        Assert.False(session.Snapshot.StopAfterCurrent);
        await UntilAsync(() => harness.Engine.Loads.Any(item => item.ItemId == "entry-2"));
    }

    [Fact]
    public async Task SourceMarkersRequireAnUnambiguousPairAndSurviveThumbnailMerge()
    {
        var token = TestContext.Current.CancellationToken;
        await using var harness = new Harness();
        using var api = new EmbyApi(Guid.NewGuid());
        var reader = new PlaybackTimelineReader(api, null);
        static long At(int seconds) => TimeSpan.FromSeconds(seconds).Ticks;
        static EmbyChapter Mark(string type, int seconds) => new(At(seconds), "片头", null) { MarkerType = type };
        var start = Mark("IntroStart", 8);
        var end = Mark("IntroEnd", 80);
        var credits = Mark("CreditsStart", 440);
        var timeline = await reader.ChaptersAsync(harness.Account, "episode", [end, start, credits], true, token);
        timeline = timeline.Merge(new([], [new(0, new("episode", ImageKind.Thumbnail, "cover"))]));
        Assert.Equal(At(80), timeline.IntroEndAt(At(8), At(600)));
        Assert.Null(timeline.IntroEndAt(At(80), At(600)));
        Assert.Null(timeline.IntroEndAt(At(9), At(70)));
        Assert.True(timeline.ShouldOfferNext(At(440), At(600)));
        Assert.False(timeline.ShouldOfferNext(At(455), At(600)));
        Assert.True(timeline.ShouldOfferNext(At(581), At(600)));
        foreach (EmbyChapter?[] raw in new EmbyChapter?[][]
            { [start], [end], [end, start, start], [start, end, Mark("CreditsStart", 40)],
              [start, Mark("IntroEnd", 2)], [new(0, "片头", null), new(At(80), "正片", null)] })
        {
            var ignored = await reader.ChaptersAsync(harness.Account, "episode", raw, true, token);
            Assert.Null(ignored.Intro);
        }
    }
}
