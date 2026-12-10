using System.Diagnostics;
using Mambo.App.Themes;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Mambo.App.Views.Controls;

/// <summary>
/// 横向卡片行的滚动行为，首页卡片行与详情页的集、演职人员共用：
/// 竖向滚轮留给页面，横向滚轮或 Shift+滚轮滚动本行；鼠标按住拖动超过 4px 开始滚动，松开后按手速自然惯性滑行减速（不倒吸、不突兀跳位）；
/// 箭头每次翻行宽的 82%，落点对齐卡片起点，滚到头的一侧禁用，内容不足一行时不显示。
/// </summary>
internal sealed class RailScroller : IDisposable
{
    private const double DragThreshold = 4;
    private const double MinReleaseVelocity = 80;
    private const double MaxReleaseVelocity = 3200;
    private const double StopVelocity = 18;
    private const double Friction = 4.5;
    private const double ReleasePauseThresholdSeconds = 0.075;
    private const double VelocityWindowSeconds = 0.10;
    private const int MaxSamples = 8;
    private readonly UIElement surface;
    private readonly Func<double> offset;
    private readonly Func<double> max;
    private readonly Func<double> viewport;
    private readonly Action<double, bool> scrollTo;
    private readonly (double X, long Ticks)[] samples = new (double, long)[MaxSamples];
    private int sampleCount;
    private int sampleHead;
    private bool pressed;
    private bool dragging;
    private double pressX;
    private double pressOffset;
    private double dragOffset;
    private bool inertiaActive;
    private double inertiaOffset;
    private double inertiaVelocity;
    private long lastInertiaTicks;
    private DependencyObject? pressSource;
    private bool attached;
    private bool disposed;

    internal bool IsAttached => attached;
    internal bool IsPressed => pressed;
    internal bool IsDragging => dragging;
    internal bool IsGliding => inertiaActive;
    internal bool HasPointerCapture => surface.PointerCaptures is { Count: > 0 };
    private bool CanInteract => attached && !disposed && Motion.IsActive(surface);

    /// <param name="surface">接收指针事件的滚动区域。</param>
    /// <param name="offset">当前横向偏移。</param>
    /// <param name="max">最大可滚动偏移。</param>
    /// <param name="viewport">可见宽度。</param>
    /// <param name="scrollTo">滚到指定偏移；第二个参数表示是否带动画。</param>
    public RailScroller(UIElement surface, Func<double> offset, Func<double> max, Func<double> viewport, Action<double, bool> scrollTo)
    {
        this.surface = surface;
        this.offset = offset;
        this.max = max;
        this.viewport = viewport;
        this.scrollTo = scrollTo;
    }

    public void Attach()
    {
        if (attached || disposed) return;
        attached = true;
        // 卡片是按钮，会把指针事件标记为已处理，所以连已处理的也要收。
        surface.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        surface.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPressed), true);
        surface.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnMoved), true);
        surface.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnEnded), true);
        surface.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnCanceled), true);
        surface.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnCaptureLost), true);
    }

    public void Detach()
    {
        if (!attached) return;
        attached = false;
        Stop();
        surface.RemoveHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnWheel));
        surface.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPressed));
        surface.RemoveHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnMoved));
        surface.RemoveHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnEnded));
        surface.RemoveHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnCanceled));
        surface.RemoveHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnCaptureLost));
    }

    public void Stop()
    {
        StopInertia();
        pressed = dragging = false;
        sampleCount = 0;
        pressSource = null;
        surface.ReleasePointerCaptures();
        // Cancel native scrolling at the current safe position, without snapping on cancellation.
        scrollTo(Math.Clamp(offset(), 0, max()), false);
    }

    public void Dispose()
    {
        if (disposed) return;
        Detach();
        disposed = true;
    }

    private void ScrollTo(double target, bool animate) =>
        scrollTo(target, animate && Motion.AnimationsEnabled);

    private void StopInertia()
    {
        if (!inertiaActive) return;
        inertiaActive = false;
        inertiaVelocity = 0;
        CompositionTarget.Rendering -= OnInertiaFrame;
    }

    private void StartInertia(double startOffset, double initialVelocity)
    {
        StopInertia();
        if (!CanInteract || !Motion.AnimationsEnabled) return;
        var clampedVelocity = Math.Clamp(initialVelocity, -MaxReleaseVelocity, MaxReleaseVelocity);
        if (Math.Abs(clampedVelocity) < MinReleaseVelocity) return;
        var limit = max();
        if (limit <= 1) return;
        inertiaOffset = Math.Clamp(startOffset, 0, limit);
        if ((inertiaOffset <= 0 && clampedVelocity < 0) || (inertiaOffset >= limit && clampedVelocity > 0)) return;
        inertiaVelocity = clampedVelocity;
        lastInertiaTicks = Stopwatch.GetTimestamp();
        inertiaActive = true;
        CompositionTarget.Rendering += OnInertiaFrame;
    }

    private void OnInertiaFrame(object? sender, object args)
    {
        if (!inertiaActive || !CanInteract || !Motion.AnimationsEnabled)
        {
            StopInertia();
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp((now - lastInertiaTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
        lastInertiaTicks = now;
        var decay = Math.Exp(-Friction * dt);
        // 精确积分指数衰减段内的位移，高刷新率与普通刷新率下滑行距离一致。
        var step = inertiaVelocity * (1 - decay) / Friction;
        inertiaVelocity *= decay;
        var limit = max();
        var next = Math.Clamp(inertiaOffset + step, 0, limit);
        var hitEdge = (next <= 0 && inertiaVelocity < 0) || (next >= limit && inertiaVelocity > 0);
        inertiaOffset = next;
        ScrollTo(next, false);
        if (hitEdge || Math.Abs(inertiaVelocity) < StopVelocity) StopInertia();
    }

    /// <summary>卡片宽度加间距；大于 0 时翻页箭头落点吸附到它的整数倍。</summary>
    public double Pitch { get; set; }

    /// <summary>是否允许横向或 Shift+滚轮；关闭后滚轮留给外层页面。</summary>
    public bool IsWheelEnabled { get; init; } = true;

    /// <summary>按当前位置更新箭头：不能滚动时整组隐藏，到头的一侧禁用。</summary>
    public void UpdateArrows(FrameworkElement group, Control left, Control right)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var limit = max();
        var scrollable = limit > 1;
        group.Visibility = scrollable ? Visibility.Visible : Visibility.Collapsed;
        left.IsEnabled = scrollable && offset() > 1;
        right.IsEnabled = scrollable && offset() < limit - 1;
    }

    /// <summary>翻一页：行宽的 82%，落点吸附到卡片起点，并保证至少前进一张卡。</summary>
    public void Page(int direction)
    {
        if (!CanInteract) return;
        StopInertia();
        var current = offset();
        var target = Snap(current + direction * viewport() * 0.82);
        if (Pitch > 0 && Math.Abs(target - current) < 1) target = current + direction * Pitch;
        ScrollTo(Math.Clamp(target, 0, max()), true);
    }

    private double Snap(double value)
    {
        var limit = max();
        if (Pitch <= 0) return Math.Clamp(value, 0, limit);
        // 末尾不足一个卡位时停在尽头，不往回吸。
        return value >= limit - Pitch / 2 ? limit : Math.Clamp(Math.Round(value / Pitch) * Pitch, 0, limit);
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!CanInteract || !IsWheelEnabled) return;
        var properties = e.GetCurrentPoint(surface).Properties;
        var shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (!properties.IsHorizontalMouseWheel && !shift) return;
        StopInertia();
        var delta = properties.IsHorizontalMouseWheel ? properties.MouseWheelDelta : -properties.MouseWheelDelta;
        ScrollTo(Math.Clamp(offset() + delta, 0, max()), false);
        e.Handled = true;
    }

    private void RecordSample(double x, long ticks)
    {
        samples[sampleHead] = (x, ticks);
        sampleHead = (sampleHead + 1) % MaxSamples;
        if (sampleCount < MaxSamples) sampleCount++;
    }

    private double ComputeReleaseVelocity(long now)
    {
        if (sampleCount < 2) return 0;
        var newest = samples[(sampleHead - 1 + MaxSamples) % MaxSamples];
        if ((now - newest.Ticks) / (double)Stopwatch.Frequency > ReleasePauseThresholdSeconds) return 0;
        var windowTicks = (long)(VelocityWindowSeconds * Stopwatch.Frequency);
        var oldest = newest;
        for (var i = 1; i < sampleCount; i++)
        {
            var candidate = samples[(sampleHead - 1 - i + MaxSamples) % MaxSamples];
            if (newest.Ticks - candidate.Ticks <= windowTicks) oldest = candidate;
            else break;
        }
        var span = (newest.Ticks - oldest.Ticks) / (double)Stopwatch.Frequency;
        if (span < 0.008) return 0;
        // 手指/鼠标向左拖（X 变小）对应内容向右滚（offset 增大），取负号。
        return -(newest.X - oldest.X) / span;
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!CanInteract || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var point = e.GetCurrentPoint(surface);
        if (!point.Properties.IsLeftButtonPressed || max() <= 1) return;
        var currentOffset = inertiaActive ? inertiaOffset : offset();
        StopInertia();
        pressed = true;
        dragging = false;
        pressX = point.Position.X;
        pressOffset = currentOffset;
        dragOffset = currentOffset;
        sampleCount = sampleHead = 0;
        RecordSample(pressX, Stopwatch.GetTimestamp());
        pressSource = e.OriginalSource as DependencyObject;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!pressed) return;
        if (!CanInteract) { Stop(); return; }
        var currentX = e.GetCurrentPoint(surface).Position.X;
        var now = Stopwatch.GetTimestamp();
        RecordSample(currentX, now);
        var delta = currentX - pressX;
        if (!dragging)
        {
            if (Math.Abs(delta) < DragThreshold) return;
            // The move may hit a different card. Transfer capture from the original
            // press path, including a native ScrollPresenter, rather than the new hit.
            for (var source = pressSource; source is not null && !ReferenceEquals(source, surface); source = VisualTreeHelper.GetParent(source))
                if (source is UIElement { PointerCaptures.Count: > 0 } captor) captor.ReleasePointerCapture(e.Pointer);
            pressSource = null;
            if (!surface.CapturePointer(e.Pointer))
            {
                pressed = false;
                sampleCount = 0;
                return;
            }
            dragging = true;
        }
        dragOffset = Math.Clamp(pressOffset - delta, 0, max());
        ScrollTo(dragOffset, false);
        e.Handled = true;
    }

    private void FinishDrag(Pointer? pointer)
    {
        var releaseVelocity = ComputeReleaseVelocity(Stopwatch.GetTimestamp());
        var releaseOffset = Math.Clamp(dragOffset, 0, max());
        pressed = dragging = false;
        sampleCount = 0;
        pressSource = null;
        if (pointer is not null) surface.ReleasePointerCapture(pointer);
        if (Math.Abs(releaseVelocity) >= MinReleaseVelocity) StartInertia(releaseOffset, releaseVelocity);
        else ScrollTo(releaseOffset, false);
    }

    private void OnEnded(object sender, PointerRoutedEventArgs e)
    {
        if (!pressed) return;
        if (!CanInteract) { Stop(); return; }
        var wasDragging = dragging;
        if (!wasDragging)
        {
            pressed = false;
            pressSource = null;
            return;
        }
        FinishDrag(e.Pointer);
        e.Handled = true;
    }

    private void OnCanceled(object sender, PointerRoutedEventArgs e)
    {
        var wasDragging = dragging;
        Stop();
        if (wasDragging) e.Handled = true;
    }

    private void OnCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        // 卡片放弃捕获时也会冒泡到这里；只有本行自己持有的捕获丢失才算拖动结束。
        if (!dragging || !ReferenceEquals(e.OriginalSource, surface)) return;
        if (CanInteract) FinishDrag(pointer: null);
        else Stop();
    }
}
