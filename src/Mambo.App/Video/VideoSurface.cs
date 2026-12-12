using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Mambo.Core.Contracts;
using Microsoft.UI.Composition;
using Mambo.Core.Playback;

namespace Mambo.App.Video;

/// <summary>公开 API 不暴露 Player 类型。所有 Attach / Detach 和尺寸事件均在 UI 线程执行。</summary>
public sealed partial class VideoSurface : SwapChainPanel, IDisposable
{
    private nint swapChain;
    private FrameworkElement? host;
    private XamlRoot? root;
    private (int Width, int Height) outputSize;
    private (int Width, int Height) committed;
    private (int Width, int Height) wanted;
    private bool liveResize;
    private readonly CompositeTransform stretch = new();
    private readonly DispatcherQueueTimer poll;
    private readonly DispatcherQueueTimer commit;
    private long deadline;
    private double lastDpiScale = 1;
    private IPlaybackSession? demoSession;
    private PlaybackVideoBridge? playbackBridge;
    private PlaybackSession? playbackSession;
    private uint? demoColor;
    private SpriteVisual? demoVisual;
    private CompositionColorBrush? demoBrush;
    private readonly InputSystemCursor arrow = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    private double maxCornerRadius;
    private (double First, double Second) episodeViewportWidths;
    private double videoAspect = 16.0 / 9;
    private VideoFrameFit.Frame frame;
    private bool disposed;
    internal event Action<int, int>? PixelSizeRequested;
    internal event Action<string>? DiagnosticError;
    internal double DpiScale => XamlRoot?.RasterizationScale ?? 1;
    internal (int Width, int Height) PixelSize => (Math.Max(1, outputSize.Width), Math.Max(1, outputSize.Height));
    internal uint LastPresentCount => SwapChainPanelInterop.LastPresentCount(swapChain);
    internal VideoFrameFit.Frame VideoFrame => frame;
    internal (int Width, int Height) BufferSize => SwapChainPanelInterop.BufferSize(swapChain);
    internal bool IsDemoAttached => demoSession is not null;
    /// <summary>当前及参考布局的黑边共同允许的圆角，单位为 DIP；任一布局铺满时为 0。</summary>
    public double EffectiveCornerRadius { get; private set; }
    public event EventHandler? EffectiveCornerRadiusChanged;

    public VideoSurface()
    {
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        RenderTransform = stretch;
        RenderTransformOrigin = new Point(0, 0);
        poll = DispatcherQueue.CreateTimer();
        poll.Interval = TimeSpan.FromMilliseconds(8);
        poll.Tick += PollBuffer;
        commit = DispatcherQueue.CreateTimer();
        commit.Interval = TimeSpan.FromMilliseconds(40);
        commit.IsRepeating = false;
        commit.Tick += CommitBuffer;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>设置黑框的最大圆角（DIP）；只让出自然黑边，不缩小或裁剪影片。</summary>
    public void SetMaxCornerRadius(double radius)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!DispatcherQueue.HasThreadAccess) throw new InvalidOperationException("视频布局必须在界面线程执行。");
        if (!double.IsFinite(radius) || radius < 0) throw new ArgumentOutOfRangeException(nameof(radius));
        if (maxCornerRadius == radius) return;
        maxCornerRadius = radius;
        UpdateFrame();
    }

    /// <summary>选集展开和收起时的视口宽度（DIP），共用圆角与视频缓冲区；均为 0 时按单一视口布局。</summary>
    public void SetEpisodeViewportWidths(double firstWidth, double secondWidth)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!DispatcherQueue.HasThreadAccess) throw new InvalidOperationException("视频布局必须在界面线程执行。");
        if (!double.IsFinite(firstWidth) || firstWidth < 0) throw new ArgumentOutOfRangeException(nameof(firstWidth));
        if (!double.IsFinite(secondWidth) || secondWidth < 0) throw new ArgumentOutOfRangeException(nameof(secondWidth));
        var widths = (firstWidth, secondWidth);
        if (episodeViewportWidths == widths) return;
        episodeViewportWidths = widths;
        UpdateFrame();
    }

    internal void SetVideoAspect(double aspect)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!DispatcherQueue.HasThreadAccess) throw new InvalidOperationException("视频布局必须在界面线程执行。");
        if (videoAspect == aspect) return;
        videoAspect = aspect;
        UpdateFrame();
    }

    private void CommitBuffer(DispatcherQueueTimer sender, object args)
    {
        if (swapChain == 0 || BufferSize != wanted) return;
        committed = wanted;
        LayoutPanel(DpiScale);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        Detach();
        ReleaseHost();
    }

    private void ReleaseHost()
    {
        if (host is not null) host.SizeChanged -= HostSizeChanged;
        if (root is not null) root.Changed -= DpiChanged;
        host = null;
        root = null;
    }

    /// <summary>永久释放控件的计时器、光标和 Composition 资源；释放后不能再次绑定播放。</summary>
    public void Dispose()
    {
        if (disposed) return;
        if (!DispatcherQueue.HasThreadAccess) throw new InvalidOperationException("视频释放必须在界面线程执行。");
        Detach();
        disposed = true;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        ReleaseHost();
        poll.Tick -= PollBuffer;
        commit.Tick -= CommitBuffer;
        ProtectedCursor = null;
        arrow.Dispose();
        PixelSizeRequested = null;
        DiagnosticError = null;
        EffectiveCornerRadiusChanged = null;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (disposed) return;
        host = Parent as FrameworkElement;
        root = XamlRoot;
        if (host is not null) host.SizeChanged += HostSizeChanged;
        if (root is not null) root.Changed += DpiChanged;
        lastDpiScale = DpiScale;
        UpdateFrame();
    }

    // P0 内部探针入口；P1a 以后对前端只公开 Attach(IPlaybackSession)。
    internal void Attach(nint swapChainAddress)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!DispatcherQueue.HasThreadAccess) throw new InvalidOperationException("视频绑定必须在界面线程执行。");
        if (demoSession is not null) Detach();
        if (swapChainAddress == 0) { Detach(); return; }
        SwapChainPanelInterop.Bind(this, swapChainAddress);
        swapChain = swapChainAddress;
        lastDpiScale = DpiScale;
        SwapChainPanelInterop.SetScale(swapChain, DpiScale);
        committed = BufferSize;
        wanted = default;
        UpdateFrame();
    }

    public void Detach()
    {
        if (!DispatcherQueue.HasThreadAccess) throw new InvalidOperationException("视频解绑必须在界面线程执行。");
        poll.Stop();
        commit.Stop();
        playbackBridge?.Dispose(); playbackBridge = null;
        if (playbackSession is { } playback) playback.SnapshotChanged -= PlaybackChanged;
        playbackSession = null;
        if (demoSession is { } demo) demo.SnapshotChanged -= DemoChanged;
        demoSession = null;
        demoColor = null;
        if (demoVisual is not null)
        {
            ElementCompositionPreview.SetElementChildVisual(this, null);
            demoVisual.Dispose();
            demoBrush?.Dispose();
            demoVisual = null;
            demoBrush = null;
        }
        if (swapChain != 0) SwapChainPanelInterop.Bind(this, 0);
        swapChain = 0;
        HideCursor(false);
        UpdateFrame();
    }

    internal void ClearNativeSwapChain()
    {
        poll.Stop(); commit.Stop();
        if (swapChain != 0) SwapChainPanelInterop.Bind(this, 0);
        swapChain = 0;
        UpdateFrame();
    }
    /// <summary>前端绑定入口；交换链、HDR 和关闭解绑由后端桥接管理。</summary>
    public void Attach(IPlaybackSession session)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(session);
        if (!DispatcherQueue.HasThreadAccess) throw new InvalidOperationException("视频绑定必须在界面线程执行。");
        Detach();
        if (session is PlaybackSession real)
        {
            playbackSession = real;
            UpdateFrame();
            real.SnapshotChanged += PlaybackChanged;
            playbackBridge = new(this, real);
            return;
        }
        if (session.Snapshot.EngineKind != EngineKind.Demo)
            throw new AppException(new AppError(AppErrorKind.Player, ErrorCodes.PlaybackFailed, "此播放会话不支持内置视频画面。", false));
        demoSession = session;
        UpdateFrame();
        session.SnapshotChanged += DemoChanged;
        DemoChanged(session, EventArgs.Empty);
    }
    private void PlaybackChanged(object? sender, EventArgs args)
    {
        if (sender == playbackSession && playbackSession?.Snapshot.Phase == PlayerPhase.Closed) Detach();
    }

    private void DemoChanged(object? sender, EventArgs args)
    {
        if (sender != demoSession || demoSession is null) return;
        var snapshot = demoSession.Snapshot;
        if (snapshot.Phase == PlayerPhase.Closed) { Detach(); return; }
        var color = snapshot.DemoColorArgb ?? 0xFF203048u;
        if (color == demoColor) return;
        demoColor = color;
        var value = new Windows.UI.Color
        {
            A = (byte)(color >> 24), R = (byte)(color >> 16), G = (byte)(color >> 8), B = (byte)color,
        };
        if (demoBrush is not null) { demoBrush.Color = value; return; }
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        demoBrush = compositor.CreateColorBrush(value);
        demoVisual = compositor.CreateSpriteVisual();
        demoVisual.RelativeSizeAdjustment = System.Numerics.Vector2.One;
        demoVisual.Brush = demoBrush;
        ElementCompositionPreview.SetElementChildVisual(this, demoVisual);
    }

    public void HideCursor(bool hide) { if (!disposed) ProtectedCursor = hide ? null : arrow; }
    public void SetLiveResize(bool active)
    {
        liveResize = active;
        if (active) { poll.Stop(); commit.Stop(); wanted = default; }
        else RequestSize();
    }

    private void HostSizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateFrame();
    }

    private void DpiChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (Math.Abs(lastDpiScale - DpiScale) < 0.0001) return;
        lastDpiScale = DpiScale;
        SwapChainPanelInterop.SetScale(swapChain, DpiScale);
        UpdateFrame();
    }

    private void UpdateFrame()
    {
        if (host is null) return;
        var scale = DpiScale;
        var width = Math.Max(0, (int)Math.Round(host.ActualWidth * scale));
        var height = Math.Max(0, (int)Math.Round(host.ActualHeight * scale));
        var radius = (int)Math.Min(Math.Floor(maxCornerRadius * scale), Math.Min(width, height) / 2);
        // 实际视口只决定显示位置。选集动画期间窗口大小不变，不能用逐帧变化的宽度重设 mpv 输出。
        var native = playbackSession is not null || swapChain != 0;
        if (native && episodeViewportWidths is { First: > 0, Second: > 0 } references)
        {
            var first = (int)Math.Round(references.First * scale);
            var second = (int)Math.Round(references.Second * scale);
            radius = VideoFrameFit.ComputeSharedRadius(first, second, height, radius, videoAspect);
            frame = VideoFrameFit.Compute(width, height, radius, videoAspect);
            outputSize = VideoFrameFit.ComputeSharedBuffer(first, second, height, radius, videoAspect);
        }
        else
        {
            frame = native ? VideoFrameFit.Compute(width, height, radius, videoAspect) : new(0, 0, width, height, radius);
            outputSize = (frame.Width, frame.Height);
        }
        if (swapChain == 0 || committed.Width <= 0 || committed.Height <= 0) committed = outputSize;
        LayoutPanel(scale);
        var effective = frame.Radius / scale;
        if (EffectiveCornerRadius != effective)
        {
            EffectiveCornerRadius = effective;
            EffectiveCornerRadiusChanged?.Invoke(this, EventArgs.Empty);
        }
        if (!liveResize) RequestSize();
    }

    private void LayoutPanel(double dpi)
    {
        if (committed.Width <= 0 || committed.Height <= 0) return;
        var width = committed.Width / dpi;
        var height = committed.Height / dpi;
        if (Width != width) Width = width;
        if (Height != height) Height = height;
        var fit = VideoFrameFit.FitBuffer(frame, committed);
        stretch.ScaleX = stretch.ScaleY = fit.Scale;
        stretch.TranslateX = fit.X / dpi;
        stretch.TranslateY = fit.Y / dpi;
    }

    private void RequestSize()
    {
        if (outputSize.Width <= 0 || outputSize.Height <= 0 || wanted == outputSize) return;
        wanted = outputSize;
        PixelSizeRequested?.Invoke(wanted.Width, wanted.Height);
        if (swapChain == 0) return;
        commit.Stop();
        deadline = Environment.TickCount64 + 1000;
        poll.Start();
    }

    private void PollBuffer(DispatcherQueueTimer sender, object args)
    {
        try
        {
            if (BufferSize == wanted) { poll.Stop(); commit.Start(); }
            else if (Environment.TickCount64 >= deadline)
            {
                poll.Stop();
                DiagnosticError?.Invoke("视频缓冲区尺寸同步超时，保留已提交尺寸。");
            }
        }
        catch { poll.Stop(); DiagnosticError?.Invoke("无法读取视频缓冲区尺寸。"); }
    }
}
