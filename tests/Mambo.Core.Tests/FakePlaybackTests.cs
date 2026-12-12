using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.Messaging;
using Mambo.Core.Contracts;
using Mambo.Core.Fakes;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Mambo.Core.Tests;

public sealed class FakePlaybackTests
{
    [Fact]
    public async Task ExplicitPauseDoesNotToggleAndOldEntryButtonsAreIgnored()
    {
        using var harness = new Harness();
        var token = TestContext.Current.CancellationToken;
        var session = await harness.Service.PreviewAsync(token);
        await harness.OpenAsync(session);
        var first = session.Snapshot.EntryGeneration;
        await session.SetPausedAsync(true, first, token);
        await session.SetPausedAsync(true, token);
        Assert.True(session.Snapshot.IsPaused);
        await session.SetPausedAsync(false, first, token);
        Assert.False(session.Snapshot.IsPaused);
        await session.NextAsync(first, token);
        await harness.OpenAsync(session);
        await Assert.ThrowsAsync<AppException>(() => session.PreviousAsync(first, token));
        await Assert.ThrowsAsync<AppException>(() => session.SetPausedAsync(true, first, token));
        Assert.False(session.Snapshot.IsPaused);
        await session.CloseAsync(token);
    }

    [Fact]
    public async Task PreviewTimelineAndLocalImagesFollowTheCurrentEpisode()
    {
        using var harness = new Harness(options: new FakeOptions { Delay = TimeSpan.Zero });
        var token = TestContext.Current.CancellationToken;
        var session = await harness.Service.PreviewAsync(token);
        await harness.OpenAsync(session);
        var images = Assert.IsAssignableFrom<ILocalPlaybackImages>(session).Images;
        var first = session.Snapshot;
        Assert.Equal(0, first.Timeline.Chapters[0].StartTicks);
        Assert.NotEqual(first.Timeline.Chapters[0].Name, first.Timeline.Chapters[^1].Name);
        var firstImage = first.Timeline.Thumbnails[0].Image;
        var lastImage = first.Timeline.Thumbnails[^1].Image;
        Assert.NotEqual(firstImage.PositionTicks, lastImage.PositionTicks);
        var firstFrame = await images.FetchAsync(firstImage, 64, cancellationToken: token);
        var lastFrame = await images.FetchAsync(lastImage, 64, cancellationToken: token);
        Assert.False(firstFrame.Span.SequenceEqual(lastFrame.Span));
        await session.NextAsync(token);
        await harness.OpenAsync(session);
        var next = session.Snapshot;
        Assert.NotEqual(first.Entry!.ItemId, next.Entry!.ItemId);
        Assert.All(next.Timeline.Chapters, chapter => Assert.Equal(next.Entry.ItemId, chapter.Image?.ItemId));
        Assert.All(next.Timeline.Thumbnails, thumb => Assert.Equal(next.Entry.ItemId, thumb.Image.ItemId));
        await session.CloseAsync(token);
    }

    [Fact]
    public async Task SubtitleDelayPreservesPauseAndSeekButResetsOnTrackAndEntryChanges()
    {
        using var harness = new Harness();
        var token = TestContext.Current.CancellationToken;
        var session = await harness.Service.PreviewAsync(token);
        await harness.OpenAsync(session);
        var generation = session.Snapshot.EntryGeneration;
        await session.SetSubtitleDelayAsync(-.3, generation, "subtitle-1", token);
        await session.TogglePauseAsync(token);
        await session.SeekAsync(TimeSpan.FromSeconds(20), token);
        await session.SelectSubtitleTrackAsync("subtitle-1", generation, token);
        Assert.Equal(-.3, session.Snapshot.SubtitleDelaySeconds);
        Assert.True(session.Snapshot.IsPaused);
        await Assert.ThrowsAsync<AppException>(() => session.SetSubtitleDelayAsync(.15, generation, "subtitle-1", token));
        await Assert.ThrowsAsync<AppException>(() => session.SetSubtitleDelayAsync(60.1, generation, "subtitle-1", token));
        Assert.Equal(-.3, session.Snapshot.SubtitleDelaySeconds);
        await session.SelectSubtitleTrackAsync("subtitle-2", generation, token);
        Assert.Equal(0, session.Snapshot.SubtitleDelaySeconds);
        Assert.Equal(SubtitleStyleKind.Ass, session.Snapshot.SubtitleStyleKind);
        await Assert.ThrowsAsync<AppException>(() => session.SetSubtitleDelayAsync(.1, generation, "subtitle-1", token));
        await session.SetSubtitleDelayAsync(.2, generation, "subtitle-2", token);
        await session.NextAsync(token);
        await harness.OpenAsync(session);
        Assert.NotEqual(generation, session.Snapshot.EntryGeneration);
        Assert.Equal(0, session.Snapshot.SubtitleDelaySeconds);
        await Assert.ThrowsAsync<AppException>(() => session.SelectSubtitleTrackAsync(null, generation, token));
        await session.SelectSubtitleTrackAsync(null, session.Snapshot.EntryGeneration, token);
        Assert.False(session.Snapshot.CanAdjustSubtitleDelay);
        Assert.Equal(SubtitleStyleKind.None, session.Snapshot.SubtitleStyleKind);
        await session.CloseAsync(token);
    }

    [Fact]
    public async Task SubtitleStyleAndLanguageSettingsApplyToNewFakeSessionsWithoutChangingTheCurrentSession()
    {
        using var harness = new Harness();
        var token = TestContext.Current.CancellationToken;
        var session = await harness.Service.PreviewAsync(token);
        await harness.OpenAsync(session);
        await harness.Settings.UpdateAsync(value => value with { PreferredAudioLanguage = "en", PreferredSubtitleLanguage = "off" }, token);
        Assert.Equal("audio-1", session.Snapshot.SelectedAudioTrackId);
        Assert.Equal("subtitle-1", session.Snapshot.SelectedSubtitleTrackId);
        var style = new SubtitleStyleSettings { FontSize = 52, OutlineSize = 2.5, BottomMargin = 60, TextColor = "#FFA040" };
        await session.SetSubtitleStyleAsync(style, session.Snapshot.EntryGeneration, token);
        Assert.Equal(style, session.Snapshot.SubtitleStyle);
        Assert.Equal(style, harness.Settings.Current.SubtitleStyle);
        await Assert.ThrowsAsync<AppException>(() => session.SetSubtitleStyleAsync(style with { FontSize = 73 }, session.Snapshot.EntryGeneration, token));
        Assert.Equal(style, session.Snapshot.SubtitleStyle);
        await session.CloseAsync(token);
        var replacement = await harness.Service.PreviewAsync(token);
        await harness.OpenAsync(replacement);
        Assert.Equal("audio-2", replacement.Snapshot.SelectedAudioTrackId);
        Assert.Null(replacement.Snapshot.SelectedSubtitleTrackId);
        Assert.Equal(style, replacement.Snapshot.SubtitleStyle);
        await replacement.CloseAsync(token);
    }

    [Fact]
    public async Task RetryRejectsOldSubtitleCommandsAndDemoImportNeverInspectsFiles()
    {
        using var harness = new Harness();
        var token = TestContext.Current.CancellationToken;
        var session = (FakePlaybackSession)await harness.Service.PreviewAsync(token);
        await harness.OpenAsync(session);
        var generation = session.Snapshot.EntryGeneration;
        await session.SetSubtitleDelayAsync(1.2, generation, "subtitle-1", token);
        Assert.False(session.Snapshot.CanImportSubtitles);
        Assert.Null(session.BeginSubtitleImport());
        await session.ImportSubtitlesAsync(null!, new InaccessibleFiles(), token);
        await session.SimulateFailureAsync(cancellationToken: token);
        await session.RetryAsync(token);
        await harness.OpenAsync(session);
        Assert.NotEqual(generation, session.Snapshot.EntryGeneration);
        Assert.Equal(0, session.Snapshot.SubtitleDelaySeconds);
        await Assert.ThrowsAsync<AppException>(() => session.SetSubtitleStyleAsync(new(), generation, token));
        await session.CloseAsync(token);
    }

    [Fact]
    public async Task FakeSettingsRejectUnsupportedLanguagesAndInvalidSubtitleStyles()
    {
        using var harness = new Harness();
        var token = TestContext.Current.CancellationToken;
        var original = harness.Settings.Current;
        await Assert.ThrowsAsync<AppException>(() => harness.Settings.UpdateAsync(value => value with { PreferredAudioLanguage = "off" }, token));
        await Assert.ThrowsAsync<AppException>(() => harness.Settings.UpdateAsync(value => value with { PreferredSubtitleLanguage = "invalid" }, token));
        await Assert.ThrowsAsync<AppException>(() => harness.Settings.UpdateAsync(value => value with { SubtitleStyle = new() { TextColor = "#FFFFFFFF" } }, token));
        await Assert.ThrowsAsync<AppException>(() => harness.Settings.UpdateAsync(value => value with { SubtitleStyle = new() { BottomMargin = double.NaN } }, token));
        Assert.Equal(original, harness.Settings.Current);
    }

    private sealed class InaccessibleFiles : IReadOnlyList<LocalSubtitleFile>
    {
        public int Count => throw new InvalidOperationException("演示不应查看真实文件。");
        public LocalSubtitleFile this[int index] => throw new InvalidOperationException("演示不应查看真实文件。");
        public IEnumerator<LocalSubtitleFile> GetEnumerator() => throw new InvalidOperationException("演示不应查看真实文件。");
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task PlaybackControlsPreserveProgressAndNotifyOnUiScheduler()
    {
        using var harness = new Harness();
        var session = await harness.Service.PlayAsync(new PlayRequest("demo-episode-001-01-01", 0), TestContext.Current.CancellationToken);
        Assert.Contains(session.Snapshot.Phase, new[] { PlayerPhase.Preparing, PlayerPhase.Opening });
        Assert.Equal(EngineKind.Demo, session.Snapshot.EngineKind);
        Assert.NotNull(session.Snapshot.DemoColorArgb);
        var changes = 0;
        session.SnapshotChanged += (_, _) => { Assert.True(harness.Scheduler.IsInCallback); changes++; };
        await harness.OpenAsync(session);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(2).Ticks, session.Snapshot.PositionTicks);
        await session.TogglePauseAsync(TestContext.Current.CancellationToken);
        harness.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(2).Ticks, session.Snapshot.PositionTicks);
        await session.SetRateAsync(2, TestContext.Current.CancellationToken);
        await session.TogglePauseAsync(TestContext.Current.CancellationToken);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(6).Ticks, session.Snapshot.PositionTicks);
        await session.SeekAsync(TimeSpan.FromSeconds(40), TestContext.Current.CancellationToken);
        await session.StepFrameAsync(FrameStepDirection.Forward, TestContext.Current.CancellationToken);
        Assert.True(session.Snapshot.IsPaused);
        Assert.InRange(session.Snapshot.PositionTicks, TimeSpan.FromSeconds(40).Ticks + 1, TimeSpan.FromSeconds(41).Ticks - 1);
        var steppedPosition = session.Snapshot.PositionTicks;
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(steppedPosition, session.Snapshot.PositionTicks);
        await session.SelectAudioTrackAsync("audio-2", TestContext.Current.CancellationToken);
        await session.SelectSubtitleTrackAsync(null, TestContext.Current.CancellationToken);
        await session.SetVolumeAsync(45, TestContext.Current.CancellationToken);
        await session.SetMutedAsync(true, TestContext.Current.CancellationToken);
        Assert.Equal("audio-2", session.Snapshot.SelectedAudioTrackId);
        Assert.Null(session.Snapshot.SelectedSubtitleTrackId);
        Assert.Equal(45, session.Snapshot.Volume);
        Assert.True(session.Snapshot.IsMuted);
        Assert.True(changes > 0);
        await session.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BufferingAndFailureDoNotAdvanceAndRetryKeepsResumePosition()
    {
        using var harness = new Harness();
        var session = (FakePlaybackSession)await harness.Service.PreviewAsync(TestContext.Current.CancellationToken);
        await harness.OpenAsync(session);
        harness.Clock.Advance(TimeSpan.FromSeconds(5));
        await session.SimulateBufferingAsync(true, TestContext.Current.CancellationToken);
        harness.Clock.Advance(TimeSpan.FromSeconds(8));
        Assert.True(session.Snapshot.IsBuffering);
        Assert.Equal(TimeSpan.FromSeconds(5).Ticks, session.Snapshot.PositionTicks);
        await session.SimulateBufferingAsync(false, TestContext.Current.CancellationToken);
        await session.SimulateFailureAsync(cancellationToken: TestContext.Current.CancellationToken);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(PlayerPhase.Failed, session.Snapshot.Phase);
        Assert.True(session.Snapshot.Error?.Retryable);
        Assert.Equal(TimeSpan.FromSeconds(5).Ticks, session.Snapshot.PositionTicks);
        await session.RetryAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PlayerPhase.Opening, session.Snapshot.Phase);
        await harness.OpenAsync(session);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(session.Snapshot.Error);
        Assert.Equal(TimeSpan.FromSeconds(6).Ticks, session.Snapshot.PositionTicks);
        await session.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task FrequentVolumeChangesDoNotFreezePlaybackBetweenTimerTicks()
    {
        using var harness = new Harness();
        var session = await harness.Service.PreviewAsync(TestContext.Current.CancellationToken);
        await harness.OpenAsync(session);
        for (var index = 0; index < 20; index++)
        {
            harness.Clock.Advance(TimeSpan.FromMilliseconds(50));
            await session.SetVolumeAsync(index, TestContext.Current.CancellationToken);
        }
        Assert.Equal(TimeSpan.FromSeconds(1).Ticks, session.Snapshot.PositionTicks);
        await session.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TwelveEpisodeSeasonEndsOnceAndUnsubscribedViewsStayQuiet()
    {
        using var harness = new Harness();
        var stoppedItems = new List<string>();
        var recipient = new object();
        harness.Messenger.Register<PlaybackStopped>(recipient, (_, message) =>
        {
            Assert.True(harness.Scheduler.IsInCallback);
            stoppedItems.Add(message.ItemId);
        });
        var ended = 0;
        harness.Service.SessionEnded += (_, _) => { Assert.True(harness.Scheduler.IsInCallback); ended++; };
        var session = await harness.Service.PreviewAsync(TestContext.Current.CancellationToken);
        await harness.OpenAsync(session);
        Assert.Equal(12, session.Snapshot.Entries.Length);
        for (var index = 0; index < 12; index++)
        {
            Assert.Equal(index, session.Snapshot.CurrentEntryIndex);
            Assert.Equal(index > 0, session.Snapshot.CanPrevious);
            Assert.Equal(index < 11, session.Snapshot.CanNext);
            await session.SeekAsync(TimeSpan.FromTicks(session.Snapshot.DurationTicks), TestContext.Current.CancellationToken);
            harness.Clock.Advance(harness.Options.PlaybackTick);
            if (index < 11) await harness.OpenAsync(session);
        }
        await session.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PlayerPhase.Closed, session.Snapshot.Phase);
        Assert.Null(harness.Service.Current);
        Assert.Equal(1, ended);
        Assert.Equal(12, stoppedItems.Distinct(StringComparer.Ordinal).Count());
        var count = 0;
        EventHandler handler = (_, _) => count++;
        session.SnapshotChanged += handler;
        session.SnapshotChanged -= handler;
        harness.Messenger.UnregisterAll(recipient);
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await session.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, count);
        Assert.Equal(1, ended);
        Assert.Equal(12, stoppedItems.Count);
        var error = await Assert.ThrowsAsync<AppException>(() => session.TogglePauseAsync(TestContext.Current.CancellationToken));
        Assert.Equal(AppErrorKind.Cancelled, error.Error.Kind);
    }

    [Fact]
    public async Task AlreadyCancelledCloseKeepsPlaying()
    {
        using var harness = new Harness();
        var session = await harness.Service.PreviewAsync(TestContext.Current.CancellationToken);
        await harness.OpenAsync(session);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.CloseAsync(new CancellationToken(true)));
        Assert.Same(session, harness.Service.Current);
        Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
        var position = session.Snapshot.PositionTicks;
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(session.Snapshot.PositionTicks > position);
    }

    [Fact]
    public async Task EntryNavigationRequiresReplacementConfirmationAndClosesOldSession()
    {
        using var harness = new Harness();
        var session = await harness.Service.PreviewAsync(TestContext.Current.CancellationToken);
        await harness.OpenAsync(session);
        await session.NextAsync(TestContext.Current.CancellationToken);
        await harness.OpenAsync(session);
        Assert.Equal(1, session.Snapshot.CurrentEntryIndex);
        var original = await Assert.ThrowsAsync<AppException>(() => harness.Service.PlayAsync(
            new PlayRequest("demo-episode-001-01-01"), TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCodes.ReplaceConfirmationRequired, original.Error.Code);
        await session.PreviousAsync(TestContext.Current.CancellationToken);
        await harness.OpenAsync(session);
        await session.SelectEntryAsync("demo-episode-001-01-08", TestContext.Current.CancellationToken);
        await harness.OpenAsync(session);
        Assert.Equal(7, session.Snapshot.CurrentEntryIndex);
        var error = await Assert.ThrowsAsync<AppException>(() => harness.Service.PlayAsync(
            new PlayRequest("demo-movie-0001"), TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCodes.ReplaceConfirmationRequired, error.Error.Code);
        Assert.Same(session, harness.Service.Current);
        var replacement = await harness.Service.PlayAsync(new PlayRequest("demo-movie-0001", 0, true), TestContext.Current.CancellationToken);
        Assert.Equal(PlayerPhase.Closed, session.Snapshot.Phase);
        Assert.Same(replacement, harness.Service.Current);
        await replacement.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ClosingDuringOpeningCancelsWorkAndDropsQueuedCallbacks()
    {
        var scheduler = new QueuedScheduler();
        using var harness = new Harness(scheduler);
        var session = await harness.Service.PreviewAsync(TestContext.Current.CancellationToken);
        var notifications = 0;
        session.SnapshotChanged += (_, _) => notifications++;
        var close = session.CloseAsync(TestContext.Current.CancellationToken);
        scheduler.Drain();
        await close;
        Assert.Equal(1, notifications);
        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        scheduler.Drain();
        Assert.Equal(PlayerPhase.Closed, session.Snapshot.Phase);
        Assert.Equal(1, notifications);
        Assert.Null(harness.Service.Current);
    }

    [Fact]
    public async Task ConfiguredOpenFailureReachesSafeFailedState()
    {
        using var harness = new Harness(options: new FakeOptions { Delay = TimeSpan.FromMilliseconds(100), FailureRate = 1 });
        var session = await harness.Service.PreviewAsync(TestContext.Current.CancellationToken);
        await harness.AdvanceUntilAsync(session, PlayerPhase.Failed);
        Assert.Equal(AppErrorKind.Network, session.Snapshot.Error?.Kind);
        Assert.Equal(ErrorCodes.NetworkUnavailable, session.Snapshot.Error?.Code);
        Assert.DoesNotContain("http", session.Snapshot.Error!.Message, StringComparison.OrdinalIgnoreCase);
        await session.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SkippedEntryNotificationUsesUiSchedulerAndMovesPastFailedEpisode()
    {
        using var harness = new Harness();
        PlaybackEntrySkippedEventArgs? skipped = null;
        harness.Service.EntrySkipped += (_, arguments) =>
        {
            Assert.True(harness.Scheduler.IsInCallback);
            skipped = arguments;
        };
        var session = (FakePlaybackSession)await harness.Service.PreviewAsync(TestContext.Current.CancellationToken);
        await harness.OpenAsync(session);
        await session.SimulateNextEntryFailureAsync(TestContext.Current.CancellationToken);
        Assert.Equal("demo-episode-001-01-02", skipped?.Entry.ItemId);
        Assert.Equal("demo.playback.skipped", skipped?.Error.Code);
        await harness.OpenAsync(session);
        Assert.Equal("demo-episode-001-01-03", session.Snapshot.Entry?.ItemId);
        await session.CloseAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ShutdownCompletesWhenUiQueueHasAlreadyStopped()
    {
        using var harness = new Harness(new StoppedScheduler());
        var session = await harness.Service.PreviewAsync(TestContext.Current.CancellationToken);
        await session.CloseAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(PlayerPhase.Closed, session.Snapshot.Phase);
        Assert.Null(harness.Service.Current);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(PlayerPhase.Closed, session.Snapshot.Phase);
    }

    private static async Task WaitForPhaseAsync(IPlaybackSession session, PlayerPhase phase)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, EventArgs arguments)
        {
            if (session.Snapshot.Phase == phase) completion.TrySetResult();
        }
        session.SnapshotChanged += Changed;
        try
        {
            Changed(null, EventArgs.Empty);
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally { session.SnapshotChanged -= Changed; }
    }

    private sealed class Harness : IDisposable
    {
        public FakeTimeProvider Clock { get; } = new();
        public UiScheduler Scheduler { get; }
        public WeakReferenceMessenger Messenger { get; } = new();
        public FakeOptions Options { get; }
        public FakePlaybackService Service { get; }
        public FakeSettingsService Settings { get; }

        public Harness(UiScheduler? scheduler = null, FakeOptions? options = null)
        {
            Scheduler = scheduler ?? new UiScheduler();
            Options = options ?? new FakeOptions { Delay = TimeSpan.FromMilliseconds(100), BufferEvery = TimeSpan.Zero };
            Settings = new FakeSettingsService(new FakeOperation(new FakeOptions { Delay = TimeSpan.Zero }, Clock), Scheduler);
            Service = new FakePlaybackService(new DemoCatalog(), new FakeOperation(Options, Clock), Options, Clock, Scheduler, Messenger, Settings);
        }

        public Task OpenAsync(IPlaybackSession session) => AdvanceUntilAsync(session, PlayerPhase.Playing);

        public async Task AdvanceUntilAsync(IPlaybackSession session, PlayerPhase phase)
        {
            for (var attempt = 0; attempt < 500 && session.Snapshot.Phase != phase; attempt++)
            {
                Clock.Advance(Options.Delay > TimeSpan.Zero ? Options.Delay : TimeSpan.FromMilliseconds(1));
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }
            Assert.Equal(phase, session.Snapshot.Phase);
        }

        public void Dispose() { Service.Dispose(); Settings.Dispose(); }
    }

    private class UiScheduler : IUiScheduler
    {
        private readonly AsyncLocal<bool> isInCallback = new();
        public bool IsInCallback => isInCallback.Value;
        public virtual bool TryEnqueue(Action action)
        {
            var previous = isInCallback.Value;
            isInCallback.Value = true;
            try { action(); }
            finally { isInCallback.Value = previous; }
            return true;
        }
    }

    private sealed class QueuedScheduler : UiScheduler
    {
        private readonly ConcurrentQueue<Action> callbacks = new();
        public override bool TryEnqueue(Action action) { callbacks.Enqueue(action); return true; }
        public void Drain()
        {
            while (callbacks.TryDequeue(out var callback)) base.TryEnqueue(callback);
        }
    }

    private sealed class StoppedScheduler : UiScheduler
    {
        public override bool TryEnqueue(Action action) => false;
    }
}
