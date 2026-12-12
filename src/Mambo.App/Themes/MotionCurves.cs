using System.Numerics;

namespace Mambo.App.Themes;

/// <summary>无 WinUI 依赖的动效曲线与选集滚动定位纯计算，便于单元测试直接校验。</summary>
internal static class MotionCurves
{
    internal static double SampleCubicBezier((Vector2 P1, Vector2 P2) spline, double t)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        var s = SolveParameter(spline.P1.X, spline.P2.X, t);
        return Math.Clamp(Evaluate(s, spline.P1.Y, spline.P2.Y), 0, 1);
    }

    internal static double InvertCubicBezier((Vector2 P1, Vector2 P2) spline, double y)
    {
        if (y <= 0) return 0;
        if (y >= 1) return 1;
        var s = SolveParameter(spline.P1.Y, spline.P2.Y, y);
        return Math.Clamp(Evaluate(s, spline.P1.X, spline.P2.X), 0, 1);
    }

    /// <summary>计算将当前集滚入视野的目标偏移；若已在安全可视区内则返回 null，不打断用户当前滚动位置。</summary>
    internal static double? ComputeEpisodeScrollOffset(
        double itemTop, double itemHeight, double currentOffset, double viewportHeight, double scrollableHeight)
    {
        if (viewportHeight <= 0 || scrollableHeight <= 0 || itemHeight <= 0) return null;
        var inset = Math.Min(8.0, Math.Max(0, (viewportHeight - itemHeight) / 4));
        var visibleTop = currentOffset + inset;
        var visibleBottom = currentOffset + viewportHeight - inset;
        if (itemTop >= visibleTop && itemTop + itemHeight <= visibleBottom) return null;
        var desired = itemTop - (viewportHeight - itemHeight) * 0.38;
        return Math.Clamp(desired, 0, scrollableHeight);
    }

    private static double SolveParameter(double c1, double c2, double target)
    {
        var lo = 0.0;
        var hi = 1.0;
        for (var i = 0; i < 32; i++)
        {
            var mid = (lo + hi) * 0.5;
            if (Evaluate(mid, c1, c2) < target) lo = mid;
            else hi = mid;
        }
        return (lo + hi) * 0.5;
    }

    private static double Evaluate(double s, double c1, double c2)
    {
        var u = 1 - s;
        return 3 * u * u * s * c1 + 3 * u * s * s * c2 + s * s * s;
    }
}
