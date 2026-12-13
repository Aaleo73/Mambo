using System.Numerics;
using System.Runtime.InteropServices;
using Mambo.App.Images;
using Mambo.App.Themes;
using Mambo.App.Views.Controls;
using Mambo.Core.Contracts;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Mambo.App.Shell;

/// <summary>The browse face's sole owner of decoded Hero artwork.</summary>
public sealed partial class HeroBackdropPresenter : Grid, IDisposable
{
    private readonly SemaphoreSlim decodeGate = new(1, 1);
    private WindowContext? window;
    private WindowMotionObserver? motionObserver;
    private WindowContrastObserver? contrastObserver;
    private ContainerVisual? root;
    private LayerVisual? artwork;
    private CompositionLinearGradientBrush? mask;
    private SpriteVisual? scrim;
    private Layer? lower;
    private Layer? upper;
    private Layer? target;
    private CancellationTokenSource? loading;
    private PreparedBackdrop? outstanding;
    private CompositionScopedBatch? batch;
    private TaskCompletionSource<bool>? transition;
    private int preparationGeneration;
    private int commitGeneration;
    private bool disposed;
    private bool highContrast;
    private bool dismissed;
    private double verticalOffset;
    private double artWidth;
    private double artHeight;
    private Vector2 appliedSize = new(-1, -1);
    private float appliedOffset = float.NaN;
    private CompositionPropertySet? scrollSource;
    private ExpressionAnimation? scrollBinding;

    public HeroBackdropPresenter()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Unloaded += OnUnloaded;
    }

    internal Task PendingTransition => transition?.Task ?? Task.CompletedTask;
    internal ImageRef? DisplayedSource => target?.Surface?.Source;
    internal LoadedImageSurface? DisplayedSurface => target?.Surface?.Surface;
    internal ImageRef? LowerSource => lower?.Surface?.Source;
    internal ImageRef? UpperSource => upper?.Surface?.Source;
    internal LoadedImageSurface? LowerSurface => lower?.Surface?.Surface;
    internal LoadedImageSurface? UpperSurface => upper?.Surface?.Surface;
    internal int DisplayedDecodeWidth => target?.Surface?.DecodeWidth ?? 0;
    // 分数 DPI 下，轮播和详情页的布局宽度可能相差一个物理像素。
    // 两页都按实际承载背景的控件取图，避免首进详情时为同一张图重新解码并替换可见表面。
    internal int RequiredDecodeWidth => ImageLoader.GetPixelWidth(Math.Max(ActualWidth, 960), XamlRoot?.RasterizationScale ?? 1);
    internal int PresentedSurfaceCount => (lower?.Surface is null ? 0 : 1) + (upper?.Surface is null ? 0 : 1);
    internal int InFlightDecodeCount { get; private set; }
    internal long FetchStartedCount { get; private set; }
    internal long DecodeStartedCount { get; private set; }
    internal bool IsTransitioning => batch is not null;

    internal void Initialize(WindowContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(disposed, this);
        if (ReferenceEquals(window, context)) return;
        motionObserver?.Dispose();
        contrastObserver?.Dispose();
        if (window is not null) window.ActiveChanged -= OnWindowActiveChanged;
        window = context;
        window.ActiveChanged += OnWindowActiveChanged;
        motionObserver = new WindowMotionObserver(context, DispatcherQueue, enabled => { if (!enabled) Settle(); });
        contrastObserver = new WindowContrastObserver(context, DispatcherQueue, ApplyContrast);
        ApplyContrast(contrastObserver.HighContrast);
    }

    internal async Task<PreparedBackdrop?> PrepareAsync(ImageRef? image, int decodeWidth, CancellationToken cancellationToken)
    {
        if (disposed) return null;
        var generation = ++preparationGeneration;
        loading?.Cancel();
        outstanding?.Dispose();
        outstanding = null;
        cancellationToken.ThrowIfCancellationRequested();
        decodeWidth = Math.Max(1, decodeWidth);
        if (highContrast || image is null || ImageLoader.Current is not { } loader)
            return outstanding = new PreparedBackdrop(null, generation, cancellationToken);
        var reusable = FindSurface(image, decodeWidth);
        if (reusable is not null)
            return outstanding = new PreparedBackdrop(reusable.Retain(), generation, cancellationToken);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        loading = cancellation;
        var token = cancellation.Token;
        var entered = false;
        LoadedImageSurface? surface = null;
        try
        {
            // A cancelled native decode is detached and disposed before the next one starts.
            await decodeGate.WaitAsync(token);
            entered = true;
            token.ThrowIfCancellationRequested();
            if (disposed || generation != preparationGeneration) return null;
            FetchStartedCount++;
            using var stream = await loader.FetchStreamAsync(image, decodeWidth, ImagePriority.Hero, token);
            token.ThrowIfCancellationRequested();
            if (stream is not null)
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                DecodeStartedCount++;
                InFlightDecodeCount++;
                try
                {
                    surface = LoadedImageSurface.StartLoadFromStream(stream, new Size(decodeWidth, decodeWidth * 9 / 16.0));
                    void Loaded(LoadedImageSurface sender, LoadedImageSourceLoadCompletedEventArgs args) =>
                        completion.TrySetResult(args.Status == LoadedImageSourceLoadStatus.Success);
                    surface.LoadCompleted += Loaded;
                    bool succeeded;
                    try
                    {
                        if (surface.DecodedPhysicalSize.Width > 0) completion.TrySetResult(true);
                        succeeded = await completion.Task.WaitAsync(token);
                    }
                    finally { surface.LoadCompleted -= Loaded; }
                    token.ThrowIfCancellationRequested();
                    if (!succeeded) { surface.Dispose(); surface = null; }
                }
                catch (Exception error) when (error is COMException or ArgumentException)
                {
                    surface?.Dispose();
                    surface = null;
                }
                finally { InFlightDecodeCount--; }
            }
            token.ThrowIfCancellationRequested();
            if (disposed || highContrast || generation != preparationGeneration) return null;
            var resource = surface is null ? null : new BackdropSurface(image, decodeWidth, surface);
            surface = null;
            return outstanding = new PreparedBackdrop(resource, generation, cancellationToken);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        finally
        {
            surface?.Dispose();
            if (entered) decodeGate.Release();
            if (ReferenceEquals(loading, cancellation)) loading = null;
        }
    }

    internal async Task<bool> CommitAsync(PreparedBackdrop prepared, bool animate, Func<bool> isCurrent, Action? committed = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(isCurrent);
        var request = ++commitGeneration;
        try
        {
            bool Valid() => !disposed && !prepared.IsDisposed && !prepared.CancellationToken.IsCancellationRequested
                && prepared.PreparationGeneration == preparationGeneration && request == commitGeneration && isCurrent();
            if (!Valid()) return false;
            // A third image never evicts either still-visible face to make room for itself.
            while (batch is not null && !IsPresented(prepared.Surface))
            {
                await PendingTransition;
                if (!Valid()) return false;
            }
            if (!Valid()) return false;
            EnsureVisuals();
            // 上一张已经随页面退出淡掉了：丢掉它，新图从空白淡入，而不是和旧图交叉溶解。
            var revealing = dismissed;
            if (dismissed)
            {
                dismissed = false;
                root!.StopAnimation("Opacity");
                lower!.SetSurface(null);
                target = null;
            }
            root!.Opacity = 1;
            if (ReferenceEquals(outstanding, prepared)) outstanding = null;
            var resource = prepared.Surface;
            var canAnimate = animate && IsLoaded && !highContrast && (window?.IsActive ?? true)
                && (motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled);
            if (resource is null || highContrast)
            {
                Settle();
                lower!.SetSurface(null);
                target = lower;
                committed?.Invoke();
                return true;
            }

            var match = ReferenceEquals(lower!.Surface, resource) ? lower : ReferenceEquals(upper!.Surface, resource) ? upper : null;
            if (match is not null)
            {
                var reversing = !ReferenceEquals(target, match);
                target = match;
                committed?.Invoke();
                if (batch is not null)
                {
                    if (!canAnimate) Settle();
                    else if (reversing) StartFade();
                }
                prepared.Dispose();
                return await CompleteCommitAsync();
            }

            var sameImage = target?.Surface?.Source == resource.Source;
            if (!canAnimate || sameImage || target?.Surface is null)
            {
                Settle();
                lower.SetSurface(prepared.TakeSurface());
                target = lower;
                committed?.Invoke();
                if (revealing && canAnimate) FadeRoot(0, 1, Motion.Content, Motion.EaseOut);
                return true;
            }

            upper!.SetSurface(prepared.TakeSurface());
            upper.Visual.Opacity = 0;
            artwork!.Children.InsertAtTop(upper.Visual);
            target = upper;
            committed?.Invoke();
            StartFade();
            return await CompleteCommitAsync();
        }
        finally
        {
            if (ReferenceEquals(outstanding, prepared)) outstanding = null;
            prepared.Dispose();
        }
    }

    private async Task<bool> CompleteCommitAsync()
    {
        await PendingTransition;
        return true;
    }

    private BackdropSurface? FindSurface(ImageRef image, int width)
    {
        if (target?.Surface is { } current && current.Source == image && current.DecodeWidth >= width) return current;
        if (lower?.Surface is { } first && first.Source == image && first.DecodeWidth >= width) return first;
        if (upper?.Surface is { } second && second.Source == image && second.DecodeWidth >= width) return second;
        return null;
    }

    private bool IsPresented(BackdropSurface? surface) => surface is not null &&
        (ReferenceEquals(lower?.Surface, surface) || ReferenceEquals(upper?.Surface, surface));

    private void EnsureVisuals()
    {
        if (root is not null) return;
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        root = compositor.CreateContainerVisual();
        mask = HeroArt.CreateEdgeFade(compositor);
        // 先合成两张图，再统一渐隐。分别遮罩后叠加会让半透明区变实，撤掉旧图时透明度突变。
        using var effect = new AlphaMaskEffect
        {
            Source = new CompositionEffectSourceParameter("Artwork"),
            AlphaMask = new CompositionEffectSourceParameter("EdgeFade"),
        };
        using var factory = compositor.CreateEffectFactory(effect);
        var brush = factory.CreateBrush();
        brush.SetSourceParameter("EdgeFade", mask);
        artwork = compositor.CreateLayerVisual();
        artwork.Effect = brush; // 未绑定的 Artwork 输入由 LayerVisual 的子树提供。
        lower = new Layer(compositor);
        upper = new Layer(compositor);
        artwork.Children.InsertAtTop(lower.Visual);
        root.Children.InsertAtTop(artwork);
        scrim = HeroArt.CreateCopyScrim(compositor, mask);
        root.Children.InsertAtTop(scrim);
        ElementCompositionPreview.SetElementChildVisual(this, root);
        BindScroll();
        ApplyGeometry();
    }

    private void StartFade()
    {
        // 中途反向只改终点，沿用合成器当前的混合比例。
        ReleaseBatch();
        var compositor = upper!.Visual.Compositor;
        batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += OnCompleted;
        transition = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // EaseOut 前 110 ms 就走完八成，400 ms 的纯淡变看起来像切换；对称曲线才是匀速感的溶解。
        using var easing = Motion.CreateEasing(compositor, Motion.Symmetric);
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.Duration = Motion.Image;
        animation.InsertKeyFrame(1, ReferenceEquals(target, upper) ? 1 : 0, easing);
        upper.Visual.StartAnimation("Opacity", animation);
        batch.End();
    }

    private void OnCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (ReferenceEquals(sender, batch)) Settle();
    }

    internal void Settle()
    {
        if (batch is null) return;
        ReleaseBatch();
        upper!.Visual.StopAnimation("Opacity");
        if (ReferenceEquals(target, upper)) (lower, upper) = (upper, lower);
        lower!.Visual.Opacity = 1;
        artwork!.Children.Remove(upper!.Visual);
        upper.SetSurface(null);
    }

    private void ReleaseBatch()
    {
        if (batch is not null)
        {
            batch.Completed -= OnCompleted;
            batch.Dispose();
            batch = null;
        }
        var completion = transition;
        transition = null;
        completion?.TrySetResult(true);
    }

    /// <param name="scroll">
    /// 所属页面 ScrollView 的表达式属性集（页面要缓存同一个对象传进来）。给了就由合成器直接让背景跟着滚动，
    /// 和前景内容逐帧同步；不给则按 <paramref name="offset"/> 静态定位。
    /// </param>
    internal void UpdateGeometry(double offset, double width, double height, CompositionPropertySet? scroll = null)
    {
        if (disposed) return;
        verticalOffset = Math.Max(0, offset);
        artWidth = Math.Max(0, width);
        artHeight = Math.Max(0, height);
        if (!ReferenceEquals(scroll, scrollSource))
        {
            scrollSource = scroll;
            BindScroll();
        }
        ApplyGeometry();
    }

    /// <summary>
    /// 背景的纵向位置用表达式绑到滚动位置上。以前是在 ViewChanged 里由界面线程逐次写 Offset：
    /// 内容由合成器按屏幕刷新率滚动，背景却要等界面线程，两者错开，大图跟着文字一顿一顿。
    /// </summary>
    private void BindScroll()
    {
        if (root is null) return;
        root.StopAnimation("Offset.Y");
        scrollBinding?.Dispose();
        scrollBinding = null;
        if (scrollSource is null) { appliedOffset = float.NaN; return; }
        // 相对起点的滚动距离是 Position - MinPosition；过滚动回弹时不让背景往下掉。
        scrollBinding = root.Compositor.CreateExpressionAnimation("Min(scroll.MinPosition.Y - scroll.Position.Y, 0)");
        scrollBinding.SetReferenceParameter("scroll", scrollSource);
        root.StartAnimation("Offset.Y", scrollBinding);
    }

    private void ApplyGeometry()
    {
        if (root is null) return;
        var size = new Vector2((float)artWidth, (float)artHeight);
        var offsetY = -(float)verticalOffset;
        var needOffset = scrollBinding is null && offsetY != appliedOffset;
        var needSize = size != appliedSize;
        if (!needOffset && !needSize) return;
        if (needOffset)
        {
            root.Offset = new Vector3(0, offsetY, 0);
            appliedOffset = offsetY;
        }
        if (needSize)
        {
            root.Size = artwork!.Size = scrim!.Size = size;
            appliedSize = size;
        }
    }

    private void ApplyContrast(bool value)
    {
        highContrast = value;
        Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        if (value) Clear();
    }

    private void OnWindowActiveChanged(object? sender, EventArgs e)
    {
        if (window?.IsActive != false) return;
        CancelPreparation();
        Settle();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CancelPreparation();
        Settle();
    }

    private void CancelPreparation()
    {
        preparationGeneration++;
        commitGeneration++;
        loading?.Cancel();
        outstanding?.Dispose();
        outstanding = null;
    }

    internal void Clear()
    {
        CancelPreparation();
        Settle();
        lower?.SetSurface(null);
        target = null;
        dismissed = false;
        if (root is null) return;
        root.StopAnimation("Opacity");
        root.Opacity = 0;
    }

    /// <summary>
    /// 换到另一部作品时调用：当前背景和旧页面一起淡出，新背景准备好后再淡入。
    /// 不这样做的话，旧海报会一直留到新页面的数据和图片都加载完。
    /// </summary>
    internal void Dismiss()
    {
        CancelPreparation();
        Settle();
        var canAnimate = root is not null && lower?.Surface is not null && IsLoaded && !highContrast && (window?.IsActive ?? true)
            && (motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled);
        if (!canAnimate) { Clear(); return; }
        dismissed = true;
        FadeRoot(null, 0, Motion.Exit, Motion.EaseIn);
    }

    private void FadeRoot(float? from, float to, TimeSpan duration, (Vector2, Vector2) spline)
    {
        var compositor = root!.Compositor;
        using var easing = Motion.CreateEasing(compositor, spline);
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        if (from is { } start) animation.InsertKeyFrame(0, start);
        animation.InsertKeyFrame(1, to, easing);
        animation.Duration = duration;
        root.StartAnimation("Opacity", animation);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Clear();
        Unloaded -= OnUnloaded;
        motionObserver?.Dispose();
        contrastObserver?.Dispose();
        if (window is not null) window.ActiveChanged -= OnWindowActiveChanged;
        window = null;
        ElementCompositionPreview.SetElementChildVisual(this, null);
        root?.StopAnimation("Offset.Y");
        scrollBinding?.Dispose();
        scrollBinding = null;
        scrollSource = null;
        if (scrim?.Brush is CompositionMaskBrush scrimMask)
        {
            scrimMask.Source?.Dispose();
            scrimMask.Dispose();
        }
        scrim?.Dispose();
        lower?.Dispose();
        upper?.Dispose();
        artwork?.Effect?.Dispose();
        artwork?.Dispose();
        mask?.Dispose();
        root?.Dispose();
        root = null;
    }

    private sealed class Layer : IDisposable
    {
        private readonly CompositionSurfaceBrush brush;
        internal Layer(Compositor compositor)
        {
            brush = compositor.CreateSurfaceBrush();
            brush.Stretch = CompositionStretch.UniformToFill;
            Visual = compositor.CreateSpriteVisual();
            Visual.RelativeSizeAdjustment = Vector2.One;
            Visual.Brush = brush;
        }
        internal SpriteVisual Visual { get; }
        internal BackdropSurface? Surface { get; private set; }
        internal void SetSurface(BackdropSurface? surface)
        {
            brush.Surface = surface?.Surface;
            Surface?.Release();
            Surface = surface;
        }
        public void Dispose() { SetSurface(null); Visual.Dispose(); brush.Dispose(); }
    }
}

internal sealed class BackdropSurface(ImageRef source, int decodeWidth, LoadedImageSurface surface)
{
    private int references = 1;
    internal ImageRef Source { get; } = source;
    internal int DecodeWidth { get; } = decodeWidth;
    internal LoadedImageSurface Surface { get; } = surface;
    internal BackdropSurface Retain() { references++; return this; }
    internal void Release() { if (--references == 0) Surface.Dispose(); }
}

/// <summary>A single-use lease; rejected or superseded preparations release their native surface.</summary>
internal sealed class PreparedBackdrop(BackdropSurface? surface, int preparationGeneration, CancellationToken cancellationToken) : IDisposable
{
    internal NavEntry? Owner { get; set; }
    internal int OwnerGeneration { get; set; }
    internal CancellationTokenSource? OwnerCancellation { get; set; }
    internal int PreparationGeneration { get; } = preparationGeneration;
    internal CancellationToken CancellationToken { get; } = cancellationToken;
    internal BackdropSurface? Surface { get; private set; } = surface;
    internal bool IsDisposed { get; private set; }
    internal BackdropSurface? TakeSurface() { var result = Surface; Surface = null; return result; }
    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        OwnerCancellation?.Dispose();
        OwnerCancellation = null;
        Surface?.Release();
        Surface = null;
    }
}
