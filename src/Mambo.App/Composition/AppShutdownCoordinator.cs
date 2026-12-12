using CommunityToolkit.Mvvm.Messaging;
using Mambo.Core.Contracts;
using Mambo.Core;
using Mambo.App.Platform;
using Microsoft.UI.Xaml;

namespace Mambo.App.Composition;

public sealed class AppShutdownCoordinator : IDisposable, IAsyncDisposable
{
    private readonly IPlaybackService playback;
    private readonly IMessenger messenger;
    private readonly BackendRuntime? backend;
    private readonly AppExceptionMonitor? exceptions;
    private Task? closing;
    public AppShutdownCoordinator(IPlaybackService playback, IMessenger messenger, BackendRuntime? backend = null)
    {
        this.playback = playback; this.messenger = messenger; this.backend = backend;
        if (backend is not null && Application.Current is { } application) exceptions = new(application, backend.Log);
    }
    public IEnumerable<AppError> StartupWarnings
    {
        get
        {
            if (backend?.Settings.StartupWarning is { } settings) yield return settings;
            if (backend?.Outbox.StartupWarning is { } outbox) yield return outbox;
        }
    }
    public Task CloseAsync() => closing ??= CloseCoreAsync();
    internal Exception? ShutdownFailure { get; private set; }

    internal void RecordShutdownFailure(string stage, Exception error)
    {
        // 容器在释放后端时可能再次等待同一失败任务，保留首次错误。
        if (ReferenceEquals(ShutdownFailure, error)) return;
        ShutdownFailure ??= error;
        backend?.Log.Exception(stage, error);
    }

    public void ReportPageFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (closing is null) backend?.Log.Exception("页面边界异常", error);
        else RecordShutdownFailure("退出时卸载页面", error);
    }
    private async Task CloseCoreAsync()
    {
        try
        {
            // 先停止播放并保存状态。页面仍可能在接收渲染回调，后端由容器在外壳卸载后释放。
            if (backend is not null) await backend.CloseAsync();
            else if (playback.Current is { } session) await session.CloseAsync(PlaybackEndReason.AppShutdown);
        }
        finally { messenger.Reset(); }
    }
    public void Dispose() { exceptions?.Dispose(); GC.SuppressFinalize(this); }
    public ValueTask DisposeAsync() => exceptions?.DisposeAsync() ?? ValueTask.CompletedTask;
}
