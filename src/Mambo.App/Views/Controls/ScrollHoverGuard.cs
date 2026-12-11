using System.Diagnostics;

namespace Mambo.App.Views.Controls;

/// <summary>
/// 滚轮滚动期间的短时悬停抑制：鼠标静止在视口内滚动列表时，
/// 避免滑过指针下方的每张卡片反复触发上浮动画与边界过渡造成画面抖动与拖影。
/// </summary>
internal static class ScrollHoverGuard
{
    private static readonly long SuppressTicks = (long)(Stopwatch.Frequency * 0.18);
    private static long suppressedUntilTicks;

    public static void NotifyWheelScroll() =>
        Volatile.Write(ref suppressedUntilTicks, Stopwatch.GetTimestamp() + SuppressTicks);

    public static bool IsSuppressed =>
        Stopwatch.GetTimestamp() < Volatile.Read(ref suppressedUntilTicks);
}
