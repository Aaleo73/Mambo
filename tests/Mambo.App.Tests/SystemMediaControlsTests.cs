using Mambo.App.Platform;
using Mambo.Core.Contracts;
using Xunit;

namespace Mambo.App.Tests;

public sealed class SystemMediaControlsTests
{
    [Fact]
    public void OnlyConfirmedEmbeddedPlaybackOwnsControlsAndProgressDoesNotRepublish()
    {
        var app = new Host();
        using var bridge = new SystemMediaControls(app, app, app.Create);
        var session = new Session();
        app.Attach(session);
        session.Set(Playing with { EngineKind = EngineKind.External });
        session.Set(Playing with { EngineKind = EngineKind.Demo });
        session.Set(Playing with { Phase = PlayerPhase.Opening });
        Assert.Empty(app.Created);
        session.Set(Playing);
        var controls = Assert.Single(app.Created);
        session.Set(Playing with { PositionTicks = 5000, IsBuffering = true });
        Assert.Equal(new(false, false, true), Assert.Single(controls.States));
        session.Set(Playing with { IsPaused = true });
        Assert.Equal(new(true, false, true), controls.States[1]);
        session.Set(Playing with { Phase = PlayerPhase.Failed });
        Assert.True(controls.Disposed);
        session.Set(Playing with { EntryGeneration = 2 });
        app.Attach(null);
        Assert.True(app.Created[1].Disposed);
    }

    [Fact]
    public void QueuedButtonsAreBoundToTheEntrySessionAndWindowLifetime()
    {
        var app = new Host();
        using var bridge = new SystemMediaControls(app, app, app.Create);
        var session = new Session();
        session.Set(Playing);
        app.Attach(session);
        var first = Assert.Single(app.Created);
        first.Press(MediaButton.Previous);
        first.Press(MediaButton.Pause);
        first.Press(MediaButton.Play);
        first.Press(MediaButton.Next);
        Assert.Empty(session.Calls);
        app.Drain();
        Assert.Equal([(MediaButton.Pause, 1L), (MediaButton.Play, 1L), (MediaButton.Next, 1L)], session.Calls);
        first.Press(MediaButton.Next);
        session.Set(Playing with { EntryGeneration = 2, CurrentEntryIndex = 1, Entry = Playing.Entries[1] });
        Assert.True(first.Disposed);
        var last = app.Created[1];
        Assert.Equal(new(false, true, false), Assert.Single(last.States));
        last.Press(MediaButton.Next);
        last.Press(MediaButton.Previous);
        app.Drain();
        Assert.Equal(4, session.Calls.Count);
        Assert.Equal((MediaButton.Previous, 2L), session.Calls[^1]);
        last.Press(MediaButton.Play);
        var replacement = new Session();
        replacement.Set(session.Snapshot);
        app.Attach(replacement);
        last.Press(MediaButton.Pause);
        app.Drain();
        Assert.Equal(4, session.Calls.Count);
        Assert.Empty(replacement.Calls);
        app.Created[^1].Press(MediaButton.Pause);
        bridge.Dispose();
        app.Drain();
        Assert.Empty(replacement.Calls);
        Assert.All(app.Created, item => Assert.True(item.Disposed));
    }

    [Fact]
    public void SystemFailureReleasesSubscriptionAndRetriesOnNextEntryOnly()
    {
        var app = new Host();
        var attempts = 0;
        using var bridge = new SystemMediaControls(app, app, callback =>
        {
            if (++attempts == 1) throw new InvalidOperationException();
            var controls = app.Create(callback);
            controls.Fail = attempts == 2;
            return controls;
        });
        var session = new Session();
        app.Attach(session);
        session.Set(Playing);
        session.Set(Playing with { IsPaused = true });
        Assert.Equal(1, attempts);
        session.Set(Playing with { EntryGeneration = 2 });
        Assert.True(Assert.Single(app.Created).Disposed);
        session.Set(Playing with { EntryGeneration = 3 });
        Assert.Single(app.Created[1].States);
        session.Set(Playing with { Phase = PlayerPhase.Closing });
        Assert.True(app.Created[1].Disposed);
    }

    private static readonly PlaybackEntry First = new("first", "第一集");
    private static readonly SessionSnapshot Playing = new()
    {
        Phase = PlayerPhase.Playing, Entry = First, EntryGeneration = 1,
        Entries = [First, new("last", "第二集")], CurrentEntryIndex = 0,
    };

    private sealed class Controls(Action<MediaButton> press) : ISystemMediaSession
    {
        public bool Disposed { get; private set; }
        public bool Fail { get; set; }
        public List<MediaControlState> States { get; } = [];
        public void Publish(MediaControlState state)
        {
            if (Fail) throw new InvalidOperationException();
            States.Add(state);
        }
        public void Press(MediaButton button) => press(button);
        public void Dispose() => Disposed = true;
    }

    private sealed class Host : IPlaybackService, IUiScheduler
    {
        private readonly Queue<Action> pending = [];
        public List<Controls> Created { get; } = [];
        public Controls Create(Action<MediaButton> press)
        {
            var controls = new Controls(press);
            Created.Add(controls);
            return controls;
        }
        public bool TryEnqueue(Action callback) { pending.Enqueue(callback); return true; }
        public void Drain() { while (pending.TryDequeue(out var action)) action(); }
        public IPlaybackSession? Current { get; private set; }
        public bool IsStarting => false;
        public event EventHandler? Changed;
        public void Attach(Session? session) { Current = session; Changed?.Invoke(this, EventArgs.Empty); }
#pragma warning disable CS0067
        public event EventHandler<PlaybackEntrySkippedEventArgs>? EntrySkipped;
        public event EventHandler<PlaybackSessionEventArgs>? SessionStarted;
        public event EventHandler<PlaybackSessionEventArgs>? SessionEnded;
#pragma warning restore CS0067
        public Task<IPlaybackSession> PlayAsync(PlayRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IPlaybackSession> PreviewAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IPlaybackSession> PreviewAsync(bool replaceCurrent, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Session : IPlaybackSession
    {
        public List<(MediaButton, long)> Calls { get; } = [];
        public SessionSnapshot Snapshot { get; private set; } = new();
        public event EventHandler? SnapshotChanged;
        public void Set(SessionSnapshot snapshot) { Snapshot = snapshot; SnapshotChanged?.Invoke(this, EventArgs.Empty); }
        private Task Record(MediaButton button, long generation) { Calls.Add((button, generation)); return Task.CompletedTask; }
        public Task SetPausedAsync(bool paused, long expectedEntryGeneration, CancellationToken cancellationToken = default) =>
            Record(paused ? MediaButton.Pause : MediaButton.Play, expectedEntryGeneration);
        public Task PreviousAsync(long expectedEntryGeneration, CancellationToken cancellationToken = default) =>
            Record(MediaButton.Previous, expectedEntryGeneration);
        public Task NextAsync(long expectedEntryGeneration, CancellationToken cancellationToken = default) =>
            Record(MediaButton.Next, expectedEntryGeneration);
        public Task TogglePauseAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task PreviousAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task NextAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetRateAsync(double rate, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetMutedAsync(bool muted, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SelectAudioTrackAsync(string? trackId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SelectSubtitleTrackAsync(string? trackId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SelectEntryAsync(string itemId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StepFrameAsync(FrameStepDirection direction, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RetryAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseAsync(PlaybackEndReason reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
