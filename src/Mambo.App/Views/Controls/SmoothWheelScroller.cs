using System.Diagnostics;
using System.Numerics;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Mambo.App.Views.Controls;

/// <summary>一次连续滚轮只启动一次 ScrollView 滚动；合成器叠加各刻度的位移。</summary>
internal sealed class SmoothWheelScroller : IDisposable
{
    private const double StepPerDetent = 132;
    private const int WheelDelta = 120;
    private const int MaxFlicks = 5;
    private static readonly TimeSpan RapidFlickWindow = TimeSpan.FromMilliseconds(100);
    private static readonly ScrollingScrollOptions Instant = new(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore);
    private static readonly ScrollingScrollOptions Animated = new(ScrollingAnimationMode.Enabled, ScrollingSnapPointsMode.Ignore);
    private static readonly string[] Channels = ["A", "B", "C", "D"];
    private static readonly TimeSpan GlideDuration = TimeSpan.FromMilliseconds(180);
    private readonly ScrollView scroller;
    private readonly ScrollingInputKinds originalIgnoredInputs;
    private readonly PointerEventHandler wheelHandler;
    private int scrollId = -1;
    private CompositionPropertySet? travel;
    private CompositionScopedBatch? batch;
    private Vector4 destinations;
    private int channel;
    private double targetOffset;
    private float pendingTravel;
    private bool disposed;
    private long lastWheelTicks;
    private int lastWheelSign;
    private int consecutiveFlicks;

    public SmoothWheelScroller(ScrollView scroller)
    {
        ArgumentNullException.ThrowIfNull(scroller);
        this.scroller = scroller;
        if (scroller.Content is Panel { Background: null } panel)
            panel.Background = new SolidColorBrush(Colors.Transparent);
        // 只关闭 ScrollView 自己的滚轮重定向。精密触控板仍由原生操作跟踪器处理，
        // 横向轨道和子控件已消费的输入不重复处理。
        originalIgnoredInputs = scroller.IgnoredInputKinds;
        scroller.IgnoredInputKinds = originalIgnoredInputs | ScrollingInputKinds.MouseWheel;
        wheelHandler = OnPointerWheelChanged;
        scroller.AddHandler(UIElement.PointerWheelChangedEvent, wheelHandler, false);
        scroller.ViewChanged += OnViewChanged;
        scroller.ScrollAnimationStarting += OnScrollAnimationStarting;
        scroller.ScrollCompleted += OnScrollCompleted;
        scroller.Unloaded += OnUnloaded;
    }

    public void Stop()
    {
        lastWheelSign = 0;
        if (scrollId < 0) return;
        ClearMotion();
        if (scroller.IsLoaded) scroller.JumpTo(scroller.VerticalOffset);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
        scroller.RemoveHandler(UIElement.PointerWheelChangedEvent, wheelHandler);
        scroller.IgnoredInputKinds = originalIgnoredInputs;
        scroller.ViewChanged -= OnViewChanged;
        scroller.ScrollAnimationStarting -= OnScrollAnimationStarting;
        scroller.ScrollCompleted -= OnScrollCompleted;
        scroller.Unloaded -= OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Stop();

    private void OnViewChanged(ScrollView sender, object args)
    {
        if (scrollId >= 0 || sender.State != ScrollingInteractionState.Idle)
            ScrollHoverGuard.NotifyWheelScroll();
    }

    private void OnScrollCompleted(ScrollView sender, ScrollingScrollCompletedEventArgs args)
    {
        // 拖动、键盘或其他程序滚动可以打断当前手势。
        if (args.CorrelationId == scrollId) ClearMotion();
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var properties = e.GetCurrentPoint(scroller).Properties;
        if (properties.IsHorizontalMouseWheel) return;
        var modifiers = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) |
            InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if ((modifiers & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0) return;
        e.Handled = TryScroll(properties.MouseWheelDelta);
    }

    internal bool TryScroll(int delta)
    {
        if (disposed || delta == 0 || !scroller.IsLoaded || !Motion.IsActive(scroller)) return false;
        ScrollHoverGuard.NotifyWheelScroll();
        var limit = scroller.ScrollableHeight;
        if (limit <= 0.5) return false;
        var detents = -delta / (double)WheelDelta;
        if (!Motion.AnimationsEnabled)
        {
            if (scrollId >= 0) ClearMotion();
            lastWheelSign = 0;
            return scroller.ScrollBy(0, detents * StepPerDetent, Instant) >= 0;
        }
        var sign = -Math.Sign(delta);
        var reversing = lastWheelSign != sign;
        var offset = scrollId < 0 || reversing ? scroller.VerticalOffset : targetOffset;
        // 到边后不积攒未消费的刻度，否则分页扩容时会突然跳过新内容。
        if (sign > 0 ? offset >= limit : offset <= 0)
        {
            if (reversing) Stop();
            return true;
        }
        var now = Stopwatch.GetTimestamp();
        // 按刻度而非事件次数加速；高分辨率鼠标的碎步按原比例移动。
        if (reversing || Stopwatch.GetElapsedTime(lastWheelTicks, now) > RapidFlickWindow)
            consecutiveFlicks = 0;
        if (delta % WheelDelta == 0)
        {
            // 系统可能把多个刻度合成一个事件。前五格逐格递增，之后按满速结算。
            var remaining = Math.Abs(delta / WheelDelta);
            var boost = 0;
            while (remaining > 0 && consecutiveFlicks < MaxFlicks)
            {
                boost += consecutiveFlicks++;
                remaining--;
            }
            detents += sign * 0.18 * (boost + remaining * MaxFlicks);
        }
        else consecutiveFlicks = 0;
        lastWheelSign = sign;
        lastWheelTicks = now;
        targetOffset = Math.Clamp(offset + detents * StepPerDetent, 0, limit);
        if (scrollId < 0)
        {
            scrollId = scroller.ScrollTo(0, targetOffset, Animated);
            return scrollId >= 0;
        }

        // ScrollTo 会排队，动画启动前的刻度已经累加到 targetOffset。
        if (travel is null) return true;
        if (reversing)
        {
            ResetTravel(travel, offset);
            AddTravel(travel, (float)(targetOffset - offset));
        }
        else
        {
            // 一帧里可能涌入多个刻度。只更新一个分量，不能让所有分量都反复从起点加速。
            if (pendingTravel == 0) CompositionTarget.Rendering += OnWheelFrame;
            pendingTravel += (float)(targetOffset - offset);
        }
        return true;
    }

    private void OnWheelFrame(object? sender, object args)
    {
        // 同一轮 Rendering 中较早的回调可能已离页或反向。
        if (pendingTravel == 0 || travel is null) return;
        var distance = pendingTravel;
        CancelPendingFrame();
        AddTravel(travel, distance);
    }

    private void CancelPendingFrame()
    {
        if (pendingTravel == 0) return;
        CompositionTarget.Rendering -= OnWheelFrame;
        pendingTravel = 0;
    }

    private void OnScrollAnimationStarting(ScrollView sender, ScrollingScrollAnimationStartingEventArgs args)
    {
        if (scrollId < 0 || args.CorrelationId != scrollId) return;
        var sources = sender.ExpressionAnimationSources;
        var compositor = sources.Compositor;
        travel = compositor.CreatePropertySet();
        var offset = sender.VerticalOffset;
        ResetTravel(travel, offset);

        // 直接驱动真实滚动位置，虚拟化、滚动条和命中测试仍由 ScrollView 管理。
        // 分页和行高估计都可能改变边界，不能在手势开始时把最大位置写死。
        var position = compositor.CreateExpressionAnimation(
            "Vector3(x, Clamp(scroll.MinPosition.Y + move.Start + move.A + move.B + move.C + move.D, scroll.MinPosition.Y, scroll.MaxPosition.Y), 0)");
        position.SetScalarParameter("x", args.StartPosition.X);
        position.SetReferenceParameter("move", travel);
        position.SetReferenceParameter("scroll", sources);
        args.Animation = position;
        AddTravel(travel, (float)(targetOffset - offset));
    }

    private void ResetTravel(CompositionPropertySet offsets, double offset)
    {
        CancelPendingFrame();
        offsets.InsertScalar("Start", (float)offset);
        foreach (var name in Channels)
        {
            if (batch is not null) offsets.StopAnimation(name);
            offsets.InsertScalar(name, 0);
        }
        destinations = default;
        channel = 0;
    }

    private void AddTravel(CompositionPropertySet offsets, float distance)
    {
        // 连续滚动时交替推进四个分量。重用一个分量时其余分量仍有速度，不会整帧静止。
        var compositor = offsets.Compositor;
        // 首刻即刻响应，连滚把新增速度摊开，避免每个刻度都瞬间加速。
        using var easing = destinations == Vector4.Zero
            ? compositor.CreateCubicBezierEasingFunction(new Vector2(0.28f, 0.78f), new Vector2(0.45f, 1))
            : compositor.CreateCubicBezierEasingFunction(new Vector2(0.24f, 0.34f), new Vector2(0.38f, 1));
        using var glide = compositor.CreateScalarKeyFrameAnimation();
        glide.Duration = GlideDuration;
        destinations[channel] += distance;
        glide.InsertKeyFrame(1, destinations[channel], easing);
        ReleaseBatch();
        batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += OnGlideCompleted;
        offsets.StartAnimation(Channels[channel], glide);
        batch.End();
        channel = (channel + 1) % Channels.Length;
    }

    private void OnGlideCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (!ReferenceEquals(sender, batch) || pendingTravel != 0) return;
        // 表达式没有自然结束点，最后一段走完后提交落点，交还原生空闲状态。
        ClearMotion();
        if (scroller.IsLoaded && scroller.State == ScrollingInteractionState.Animation)
            scroller.JumpTo(Math.Clamp(targetOffset, 0, scroller.ScrollableHeight));
    }

    private void ReleaseBatch()
    {
        if (batch is null) return;
        batch.Completed -= OnGlideCompleted;
        batch.Dispose();
        batch = null;
    }

    private void ClearMotion()
    {
        scrollId = -1;
        CancelPendingFrame();
        ReleaseBatch();
        travel?.Dispose();
        travel = null;
    }
}
