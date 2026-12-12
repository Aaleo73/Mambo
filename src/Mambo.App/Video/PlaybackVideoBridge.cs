using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using Mambo.Player.LibMpv;
using Microsoft.UI.Dispatching;

namespace Mambo.App.Video;

/// <summary>引擎与面板的后端桥接；销毁引擎前异步等待 UI 解绑。</summary>
internal sealed class PlaybackVideoBridge : IDisposable
{
    private readonly VideoSurface surface;
    private readonly PlaybackSession session;
    private readonly DispatcherQueue queue;
    private readonly DispatcherQueueTimer retry;
    private LibMpvEngine? engine;
    private HdrController? hdr;
    private AppSettings? appliedSettings;
    private MpvSwapChain? target;
    private int bindingAttempts;
    private bool disposed;

    public PlaybackVideoBridge(VideoSurface surface, PlaybackSession session)
    {
        this.surface = surface; this.session = session; queue = surface.DispatcherQueue;
        retry = queue.CreateTimer(); retry.Interval = TimeSpan.FromMilliseconds(50);
        retry.IsRepeating = false;
        retry.Tick += OnRetry;
        session.EngineChanged += EngineChanged;
        session.Detaching += DetachAsync;
        surface.PixelSizeRequested += SizeRequested;
        if (session.Settings is { } settings) settings.Changed += SettingsChanged;
        EngineChanged(session.Engine);
    }
    private void OnRetry(DispatcherQueueTimer sender, object args) => TryBind();
    private void EngineChanged(IPlayerEngine? value)
    {
        if (!queue.HasThreadAccess) { queue.TryEnqueue(() => EngineChanged(value)); return; }
        if (disposed || !ReferenceEquals(session.Engine, value) || ReferenceEquals(engine, value)) return;
        ReleaseEngine();
        engine = value as LibMpvEngine;
        appliedSettings = null;
        if (engine is null) { surface.ClearNativeSwapChain(); return; }
        engine.SwapChainChanged += SwapChainChanged;
        engine.VideoAspectChanged += VideoAspectChanged;
        ApplyVideoAspect();
        if (surface.XamlRoot?.ContentIslandEnvironment.AppWindowId is { Value: not 0 } windowId)
            hdr ??= new HdrController(windowId, queue);
        hdr?.Attach(engine.Core);
        SettingsChanged(this, EventArgs.Empty);
        var size = surface.PixelSize;
        engine.SetCompositionSize(size.Width, size.Height);
        BindLatest();
    }
    private void SwapChainChanged(MpvSwapChain _) => queue.TryEnqueue(BindLatest);

    private void BindLatest()
    {
        if (disposed || engine is null || !ReferenceEquals(session.Engine, engine)) return;
        var latest = engine.CurrentSwapChain;
        if (ReferenceEquals(latest, target)) return;
        retry.Stop();
        target = latest;
        bindingAttempts = 0;
        TryBind();
    }

    private void VideoAspectChanged(double aspect)
    {
        // 和交换链通知一样，只读取当前引擎最新值，忽略排队中的旧引擎通知。
        queue.TryEnqueue(() => { if (!disposed) ApplyVideoAspect(); });
    }
    private void ApplyVideoAspect()
    {
        // 新引擎尚无比例时沿用 Surface 上次的值；首次由 Surface 默认 16:9。
        if (engine?.VideoAspect is > 0 and var aspect) surface.SetVideoAspect(aspect);
    }
    private void TryBind()
    {
        if (disposed || engine is not { } owner || !ReferenceEquals(session.Engine, owner) ||
            target is not { IsClosed: false, IsInvalid: false } current || !ReferenceEquals(owner.CurrentSwapChain, current)) return;
        try { surface.Attach(current.Address); }
        catch (Exception error)
        {
            // 面板可晚于交换链初始化。只有实际失败的当前交换链需要重试。
            if (++bindingAttempts <= 60) retry.Start();
            else session.ReportVideoBindingFailure(owner, error.HResult, () => ReferenceEquals(owner.CurrentSwapChain, current));
        }
    }
    private void SizeRequested(int width, int height)
    {
        if (!disposed) engine?.SetCompositionSize(width, height);
    }
    private void SettingsChanged(object? sender, EventArgs args)
    {
        if (disposed || engine is null) return;
        var settings = session.Settings?.Current;
        if (settings is null) return;
        // 保存选集等界面偏好也会通知这里，不能因此让 mpv 重新配置画面或解码器。
        if (settings.HdrMode != appliedSettings?.HdrMode)
            hdr?.SetMode(settings.HdrMode);
        if (settings.HardwareDecoding != appliedSettings?.HardwareDecoding)
            engine.Core.SetProperty("hwdec", settings.HardwareDecoding == HardwareDecodingMode.Off ? "no" : "d3d11va");
        appliedSettings = settings;
    }
    private Task DetachAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (queue.HasThreadAccess) DetachOnUi();
        else if (!queue.TryEnqueue(() =>
            DetachOnUi())) completion.TrySetException(new AppException(new(AppErrorKind.Player, ErrorCodes.PlaybackFailed, "界面线程已结束，无法解绑视频画面。", false)));
        return completion.Task;

        void DetachOnUi()
        {
            try
            {
                // RetryAsync 会复用会话；这里只释放旧引擎，继续订阅新引擎通知。
                ReleaseEngine();
                surface.ClearNativeSwapChain();
                completion.TrySetResult();
            }
            catch (Exception) { completion.TrySetException(new AppException(new(AppErrorKind.Player, ErrorCodes.PlaybackFailed, "视频画面解绑失败。", false))); }
        }
    }
    private void ReleaseEngine()
    {
        retry.Stop();
        if (engine is { } previous)
        {
            previous.SwapChainChanged -= SwapChainChanged;
            previous.VideoAspectChanged -= VideoAspectChanged;
        }
        hdr?.Detach();
        engine = null;
        target = null;
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        retry.Stop(); session.EngineChanged -= EngineChanged; session.Detaching -= DetachAsync;
        retry.Tick -= OnRetry;
        surface.PixelSizeRequested -= SizeRequested;
        if (session.Settings is { } settings) settings.Changed -= SettingsChanged;
        ReleaseEngine();
        hdr?.Dispose(); hdr = null;
    }
}
