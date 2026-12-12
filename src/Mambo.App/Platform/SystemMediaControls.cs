using Mambo.Core.Contracts;

namespace Mambo.App.Platform;

internal enum MediaButton { Play, Pause, Previous, Next }

// 只向系统提供控制状态。片名、封面、路径和播放进度不进入锁屏或系统媒体卡片。
internal readonly record struct MediaControlState(bool Paused, bool CanPrevious, bool CanNext);

internal interface ISystemMediaSession : IDisposable
{
    void Publish(MediaControlState state);
}

/// <summary>由主窗口拥有，独立于播放页可见性和窗口焦点。仅原生按钮可从非 UI 线程进入。</summary>
internal sealed class SystemMediaControls : IDisposable
{
    private readonly IPlaybackService playback;
    private readonly IUiScheduler scheduler;
    private readonly Func<Action<MediaButton>, ISystemMediaSession> createSession;
    private IPlaybackSession? owner;
    private ISystemMediaSession? controls;
    private CancellationTokenSource? subscription;
    private long? generation;
    private MediaControlState? published;
    private bool disposed;

    public SystemMediaControls(IPlaybackService playback, IUiScheduler scheduler,
        Func<Action<MediaButton>, ISystemMediaSession> createSession)
    {
        this.playback = playback;
        this.scheduler = scheduler;
        this.createSession = createSession;
        playback.Changed += Refresh;
        Refresh(null, EventArgs.Empty);
    }

    private void Refresh(object? sender, EventArgs args)
    {
        if (disposed) return;
        var current = playback.Current;
        if (!ReferenceEquals(current, owner))
        {
            if (owner is not null) owner.SnapshotChanged -= Refresh;
            Release();
            owner = current;
            if (owner is not null) owner.SnapshotChanged += Refresh;
        }

        if (current?.Snapshot is not { EngineKind: EngineKind.Embedded, Phase: PlayerPhase.Playing, Entry: not null } snapshot)
        {
            Release();
            return;
        }

        var state = new MediaControlState(snapshot.IsPaused, snapshot.CanPrevious, snapshot.CanNext);
        try
        {
            if (generation != snapshot.EntryGeneration)
            {
                Release();
                var entry = snapshot.EntryGeneration;
                generation = entry;
                subscription = new();
                var token = subscription.Token;
                controls = createSession(button => scheduler.TryEnqueue(() => _ = ExecuteAsync(current, entry, button, token)));
            }
            if (controls is null || state == published) return;
            controls.Publish(state);
            published = state;
        }
        catch (Exception)
        {
            // 系统组件缺失或窗口正在销毁时保留应用内控制。本条目不随进度通知反复激活 COM。
            Release();
            generation = snapshot.EntryGeneration;
        }
    }

    private async Task ExecuteAsync(IPlaybackSession session, long entry, MediaButton button, CancellationToken token)
    {
        if (token.IsCancellationRequested || disposed || controls is null || generation != entry || !ReferenceEquals(session, owner) ||
            !ReferenceEquals(session, playback.Current) || session.Snapshot is not
                { Phase: PlayerPhase.Playing, EngineKind: EngineKind.Embedded } snapshot || snapshot.EntryGeneration != entry)
            return;

        try
        {
            await (button switch
            {
                MediaButton.Play => session.SetPausedAsync(false, entry, token),
                MediaButton.Pause => session.SetPausedAsync(true, entry, token),
                MediaButton.Previous when snapshot.CanPrevious => session.PreviousAsync(entry, token),
                MediaButton.Next when snapshot.CanNext => session.NextAsync(entry, token),
                _ => Task.CompletedTask,
            });
        }
        catch (AppException) { } // 状态检查后仍可能切集或关闭，勿将旧按键应用到新会话。
        catch (OperationCanceledException) { }
    }

    private void Release()
    {
        var previous = controls;
        controls = null;
        generation = null;
        published = null;
        subscription?.Cancel();
        subscription?.Dispose();
        subscription = null;
        previous?.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        playback.Changed -= Refresh;
        if (owner is not null) owner.SnapshotChanged -= Refresh;
        owner = null;
        Release();
    }
}
