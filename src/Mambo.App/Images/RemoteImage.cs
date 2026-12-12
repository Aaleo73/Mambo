using System.Diagnostics;
using Mambo.App.Themes;
using Mambo.App.Views.Controls;
using Mambo.Core.Contracts;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;

namespace Mambo.App.Images;

/// <summary>
/// 远程图片：只有冷图就绪时淡入；父级交接、缓存与非活动页面直接落终态。
/// 换绑和卸载使旧加载失效，不为每张卡片订阅原生设置。
/// </summary>
public sealed partial class RemoteImage : Grid, IMotionParticipant
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source), typeof(object), typeof(RemoteImage),
        new PropertyMetadata(null, (d, _) => ((RemoteImage)d).Reload()));
    public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.Register(nameof(DecodeWidth), typeof(double), typeof(RemoteImage),
        new PropertyMetadata(0d, (d, _) => ((RemoteImage)d).QueueResolutionRefresh()));
    public static readonly DependencyProperty PriorityProperty = DependencyProperty.Register(nameof(Priority), typeof(ImagePriority), typeof(RemoteImage),
        new PropertyMetadata(ImagePriority.Visible));
    public static readonly DependencyProperty StretchProperty = DependencyProperty.Register(nameof(Stretch), typeof(Stretch), typeof(RemoteImage),
        new PropertyMetadata(Stretch.UniformToFill, (d, e) => ((RemoteImage)d).brush.Stretch = (Stretch)e.NewValue));

    private readonly ImageBrush brush = new() { Stretch = Stretch.UniformToFill };
    private CompositionScopedBatch? fadeBatch;
    private CancellationTokenSource? loading;
    private XamlRoot? observedRoot;
    private int generation;
    private int displayedPixelWidth;
    private int requestedPixelWidth;
    private bool resolutionQueued;
    private bool loadQueued;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? resizeDebounce;
    private double observedScale;

    public RemoteImage()
    {
        Background = brush;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) QueueResolutionRefresh(); };
    }

    /// <summary>ImageRef；用 object 类型，避免 XAML 元数据为带 init 属性的 record 生成 setter。</summary>
    public object? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public double DecodeWidth { get => (double)GetValue(DecodeWidthProperty); set => SetValue(DecodeWidthProperty, value); }
    public ImagePriority Priority { get => (ImagePriority)GetValue(PriorityProperty); set => SetValue(PriorityProperty, value); }
    public Stretch Stretch { get => (Stretch)GetValue(StretchProperty); set => SetValue(StretchProperty, value); }

    /// <summary>图片不铺满时（Uniform）在水平方向靠哪边，默认居中。</summary>
    public AlignmentX ImageAlignmentX { get => brush.AlignmentX; set => brush.AlignmentX = value; }

    /// <summary>图片不铺满时（Uniform）在垂直方向靠哪边，默认居中。</summary>
    public AlignmentY ImageAlignmentY { get => brush.AlignmentY; set => brush.AlignmentY = value; }

    /// <summary>当前显示的位图；还没有图时为 null。</summary>
    public ImageSource? CurrentImage => brush.ImageSource;

    /// <summary>图片已显示（用于需要在图片到位后再开始的动画）。</summary>
    public event EventHandler? ImageOpened;
    /// <summary>开始换图：叠在图上的文字应先藏起来。</summary>
    public event EventHandler? Pending;
    /// <summary>这张图有了结果（显示出来、没有图或加载失败）；参数表示是否需要淡入。</summary>
    public event EventHandler<bool>? Settled;

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (observedRoot is not null) observedRoot.Changed -= OnRootChanged;
        observedRoot = XamlRoot;
        observedScale = observedRoot?.RasterizationScale ?? 1;
        if (observedRoot is not null) observedRoot.Changed += OnRootChanged;
        Reload();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (observedRoot is not null) observedRoot.Changed -= OnRootChanged;
        observedRoot = null;
        StopResizeDebounce();
        Cancel();
        brush.ImageSource = null;
        displayedPixelWidth = 0;
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (sender.RasterizationScale == observedScale) return;
        observedScale = sender.RasterizationScale;
        QueueResolutionRefresh();
    }

    private double DisplayWidth => Math.Max(DecodeWidth > 0 ? DecodeWidth : 0, ActualWidth);

    private void QueueResolutionRefresh()
    {
        if (loadQueued || !IsLoaded || XamlRoot is not { } root) return;
        var width = ImageLoader.GetPixelWidth(DisplayWidth, root.RasterizationScale);
        if (width <= Math.Max(displayedPixelWidth, requestedPixelWidth)) return;
        // 已有成图且正在调整窗口尺寸时防抖 110ms，拖动期间靠 GPU 平滑缩放、停手后再补齐精确分辨率，避免整屏连续重解码。
        if (brush.ImageSource is not null)
        {
            if (resizeDebounce is null)
            {
                resizeDebounce = DispatcherQueue.CreateTimer();
                resizeDebounce.Interval = TimeSpan.FromMilliseconds(110);
                resizeDebounce.IsRepeating = false;
                resizeDebounce.Tick += OnResizeDebounceTick;
            }
            resizeDebounce.Start();
            return;
        }
        if (resolutionQueued) return;
        resolutionQueued = true;
        // 首次拿到布局宽度时立即在当前轮布局后补齐加载，不增加冷启延迟。
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            resolutionQueued = false;
            TryUpgradeResolution();
        })) resolutionQueued = false;
    }

    private void OnResizeDebounceTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => TryUpgradeResolution();

    private void StopResizeDebounce()
    {
        if (resizeDebounce is null) return;
        resizeDebounce.Stop();
        resizeDebounce.Tick -= OnResizeDebounceTick;
        resizeDebounce = null;
    }

    private void TryUpgradeResolution()
    {
        if (loadQueued || !IsLoaded || XamlRoot is null) return;
        var width = ImageLoader.GetPixelWidth(DisplayWidth, XamlRoot.RasterizationScale);
        if (width > Math.Max(displayedPixelWidth, requestedPixelWidth)) Reload(keepCurrent: true);
    }

    private void Cancel()
    {
        generation++;
        loadQueued = false;
        resizeDebounce?.Stop();
        SettleMotion();
        loading?.Cancel();
        loading?.Dispose();
        loading = null;
        requestedPixelWidth = 0;
    }

    private void Reload(bool keepCurrent = false)
    {
        Cancel();
        if (!IsLoaded || XamlRoot is not { } root)
        {
            if (!keepCurrent && displayedPixelWidth > 0)
            {
                brush.ImageSource = null;
                displayedPixelWidth = 0;
                Pending?.Invoke(this, EventArgs.Empty);
            }
            return;
        }
        if (Source is not ImageRef image || ImageLoader.Current is not { } loader)
        {
            brush.ImageSource = null;
            displayedPixelWidth = 0;
            Settled?.Invoke(this, false);
            return;
        }
        var width = DisplayWidth;
        var scale = root.RasterizationScale;
        var pixelWidth = ImageLoader.GetPixelWidth(width, scale);
        if (pixelWidth > 0 && loader.TryGetDecoded(image, pixelWidth) is { } cached)
        {
            // 复用容器时让缓存命中的新图直接替换旧图，角标无需先隐藏再显示。
            displayedPixelWidth = pixelWidth;
            Show(cached, animate: false);
            return;
        }
        if (!keepCurrent)
        {
            brush.ImageSource = null;
            displayedPixelWidth = 0;
            Pending?.Invoke(this, EventArgs.Empty);
        }
        if (pixelWidth == 0) return;
        if (!keepCurrent && Priority != ImagePriority.Hero)
        {
            loadQueued = true;
            loader.QueueCard(this, generation);
            return;
        }
        LoadAsync(loader, image, width, scale, pixelWidth);
    }

    internal void CancelQueuedLoad(int version)
    {
        if (generation == version) loadQueued = false;
    }

    internal bool StartQueuedLoad(ImageLoader loader, int version)
    {
        if (generation != version || !loadQueued) return false;
        loadQueued = false;
        if (!IsLoaded || XamlRoot is not { } root || Source is not ImageRef image) return false;
        var width = DisplayWidth;
        var scale = root.RasterizationScale;
        var pixelWidth = ImageLoader.GetPixelWidth(width, scale);
        if (pixelWidth == 0) return false;
        LoadAsync(loader, image, width, scale, pixelWidth);
        return true;
    }

    private async void LoadAsync(ImageLoader loader, ImageRef image, double width, double scale, int pixelWidth)
    {
        var cts = new CancellationTokenSource();
        var version = generation;
        var token = cts.Token;
        loading = cts;
        requestedPixelWidth = pixelWidth;
        var hadImage = brush.ImageSource is not null;
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            var bitmap = await loader.LoadAsync(image, width, scale, Priority, token);
            if (token.IsCancellationRequested || version != generation || !IsLoaded) return;
            if (bitmap is not null)
            {
                displayedPixelWidth = pixelWidth;
                // 本地内存/磁盘快速命中的图直接清晰落位，避免滚动中大量卡片半透明淡入造成视觉拖影。
                var elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                Show(bitmap, animate: !hadImage && elapsedMs > 45 && !ScrollHoverGuard.IsSuppressed);
            }
            else if (!hadImage) Settled?.Invoke(this, false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(loading, cts))
            {
                loading = null;
                // 保留已尝试的尺寸；缺图或升级失败不因无关布局通知反复请求。
            }
            cts.Dispose();
        }
    }

    private void Show(ImageSource source, bool animate)
    {
        brush.ImageSource = source;
        var reveal = animate && IsLoaded && Motion.IsActive(this) && Motion.AnimationsEnabled && !Motion.IsEntranceSuppressed(this);
        if (reveal)
        {
            var visual = ElementCompositionPreview.GetElementVisual(this);
            visual.Opacity = 0;
            var compositor = visual.Compositor;
            using var easing = Motion.CreateEasing(compositor, Motion.EaseOut);
            using var animation = compositor.CreateScalarKeyFrameAnimation();
            animation.InsertKeyFrame(1, 1, easing);
            animation.Duration = Motion.Feedback;
            fadeBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            fadeBatch.Completed += OnFadeCompleted;
            visual.StartAnimation("Opacity", animation);
            fadeBatch.End();
        }
        ImageOpened?.Invoke(this, EventArgs.Empty);
        Settled?.Invoke(this, reveal);
    }

    internal bool IsRevealing => fadeBatch is not null;
    internal bool IsLoading => loadQueued || loading is not null;

    public void SettleMotion()
    {
        if (fadeBatch is not { } batch) return;
        fadeBatch = null;
        batch.Completed -= OnFadeCompleted;
        batch.Dispose();
        var visual = ElementCompositionPreview.GetElementVisual(this);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1;
    }

    private void OnFadeCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (ReferenceEquals(sender, fadeBatch)) SettleMotion();
    }
}
