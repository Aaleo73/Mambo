using System.Diagnostics;
using Mambo.App.Themes;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Mambo.App.Views.Controls;

/// <summary>
/// 竖向 ScrollViewer 的高刷平滑鼠标滚轮驱动：
/// 在 ScrollViewer.Content 层拦截普通鼠标竖向滚轮（先于 ScrollViewer 默认步进处理），
/// 精密触控板、触摸、笔、Shift/Ctrl 组合与横向滚轮完全交给系统原生处理；
/// 按屏幕实际刷新率通过指数阻尼平滑推进偏移，消除离散滚轮步进在 144/165Hz 屏幕上的顿挫与视觉拖影。
/// </summary>
internal sealed class SmoothWheelScroller : IDisposable
{
    private const double StepPerDetent = 132;
    private const double Smoothing = 16.0;
    private const double StopEpsilon = 0.4;
    private const double RapidFlickWindowSeconds = 0.14;
    private const double MaxVelocityBoost = 1.45;

    private readonly ScrollViewer scroller;
    private readonly UIElement wheelTarget;
    private readonly PointerEventHandler wheelHandler;
    private bool active;
    private bool disposed;
    private double currentOffset;
    private double targetOffset;
    private double lastAppliedOffset;
    private long lastFrameTicks;
    private long activityVersion;
    private long lastWheelTicks;
    private int lastWheelSign;
    private int consecutiveFlicks;

    public SmoothWheelScroller(ScrollViewer scroller)
    {
        ArgumentNullException.ThrowIfNull(scroller);
        this.scroller = scroller;
        if (scroller.Content is UIElement content)
        {
            if (content is Panel { Background: null } panel)
                panel.Background = new SolidColorBrush(Colors.Transparent);
            wheelTarget = content;
        }
        else
        {
            wheelTarget = scroller;
        }
        wheelHandler = OnPointerWheelChanged;
        // 挂在内容元素上以早于 ScrollViewer 自身的 OnPointerWheelChanged 类处理器接管鼠标滚轮。
        wheelTarget.AddHandler(UIElement.PointerWheelChangedEvent, wheelHandler, false);
        scroller.Unloaded += OnUnloaded;
    }

    public void Stop()
    {
        if (!active) return;
        active = false;
        consecutiveFlicks = 0;
        lastWheelSign = 0;
        CompositionTarget.Rendering -= OnRendering;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
        wheelTarget.RemoveHandler(UIElement.PointerWheelChangedEvent, wheelHandler);
        scroller.Unloaded -= OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Stop();

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (disposed || e.Handled) return;
        ScrollHoverGuard.NotifyWheelScroll();
        if (!Motion.AnimationsEnabled || !Motion.IsActive(scroller) || !scroller.IsLoaded) return;
        activityVersion = Motion.ActivityVersion;
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;

        var properties = e.GetCurrentPoint(scroller).Properties;
        if (properties.IsHorizontalMouseWheel) return;
        var shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        var ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (shift || ctrl) return;

        var rawDelta = properties.MouseWheelDelta;
        if (rawDelta == 0) return;

        var limit = scroller.ScrollableHeight;
        if (limit <= 0.5) return;

        var sign = rawDelta > 0 ? -1 : 1; // 向上滚（正值）减小偏移，向下滚（负值）增大偏移。
        var now = Stopwatch.GetTimestamp();
        if (lastWheelSign == sign && (now - lastWheelTicks) / (double)Stopwatch.Frequency <= RapidFlickWindowSeconds)
            consecutiveFlicks = Math.Min(consecutiveFlicks + 1, 6);
        else
            consecutiveFlicks = 0;
        lastWheelSign = sign;
        lastWheelTicks = now;

        var boost = 1.0 + Math.Min(consecutiveFlicks * 0.08, MaxVelocityBoost - 1.0);
        var step = -(rawDelta / 120.0) * StepPerDetent * boost;

        var actual = scroller.VerticalOffset;
        if (!active || Math.Abs(actual - lastAppliedOffset) > 2.5)
        {
            currentOffset = actual;
            targetOffset = actual;
        }
        else if ((targetOffset - currentOffset) * step < 0)
        {
            // 反向滚动立刻响应，不拖着旧方向的余量。
            targetOffset = currentOffset;
        }

        var nextTarget = Math.Clamp(targetOffset + step, 0, limit);
        if (Math.Abs(nextTarget - currentOffset) < StopEpsilon && !active)
        {
            // 已经顶到尽头：仍消耗滚轮事件，避免默认步进抖动。
            e.Handled = true;
            return;
        }

        targetOffset = nextTarget;
        e.Handled = true;

        if (!active)
        {
            active = true;
            lastAppliedOffset = currentOffset;
            lastFrameTicks = now;
            CompositionTarget.Rendering += OnRendering;
        }
    }

    private void OnRendering(object? sender, object args)
    {
        if (!active || disposed || !scroller.IsLoaded || !Motion.AnimationsEnabled)
        {
            Stop();
            return;
        }
        // 失活会立即使祖先检查失效；同一次滚动的其余帧复用输入时的结果。
        if (activityVersion != Motion.ActivityVersion)
        {
            if (!Motion.IsActive(scroller)) { Stop(); return; }
            activityVersion = Motion.ActivityVersion;
        }

        // 外部（拖动滚动条、键盘翻页、筛选重置回顶）改动了位置时立即交还控制权。
        var actual = scroller.VerticalOffset;
        if (Math.Abs(actual - lastAppliedOffset) > 2.5)
        {
            Stop();
            return;
        }

        var limit = scroller.ScrollableHeight;
        targetOffset = Math.Clamp(targetOffset, 0, limit);
        var remaining = targetOffset - currentOffset;
        if (Math.Abs(remaining) <= StopEpsilon)
        {
            currentOffset = targetOffset;
            lastAppliedOffset = currentOffset;
            scroller.ChangeView(null, currentOffset, null, true);
            Stop();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp((now - lastFrameTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
        lastFrameTicks = now;

        // 指数阻尼：与刷新率无关，60Hz/144Hz/165Hz 曲线完全一致。
        var alpha = 1.0 - Math.Exp(-Smoothing * dt);
        currentOffset = Math.Clamp(currentOffset + remaining * alpha, 0, limit);
        lastAppliedOffset = currentOffset;
        ScrollHoverGuard.NotifyWheelScroll();
        scroller.ChangeView(null, currentOffset, null, true);
    }
}
