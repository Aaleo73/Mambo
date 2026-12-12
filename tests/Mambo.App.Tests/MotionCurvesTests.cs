using System.Numerics;
using Mambo.App.Themes;
using Xunit;

namespace Mambo.App.Tests;

public sealed class MotionCurvesTests
{
    private static readonly (Vector2 P1, Vector2 P2) Symmetric = (new(1f / 3f, 0f), new(2f / 3f, 1f));
    private static readonly (Vector2 P1, Vector2 P2) ModeEase = (new(0.22f, 0.52f), new(0.32f, 1f));

    [Fact]
    public void SymmetricSplineMatchesSmoothstep()
    {
        foreach (var t in new[] { 0.0, 0.15, 0.3, 0.5, 0.72, 0.9, 1.0 })
        {
            var expected = t * t * (3 - 2 * t);
            Assert.Equal(expected, MotionCurves.SampleCubicBezier(Symmetric, t), precision: 5);
        }
    }

    [Fact]
    public void ModeEaseIsMonotonicAndRoundTripsWithInverse()
    {
        var previous = -1.0;
        for (var i = 0; i <= 20; i++)
        {
            var t = i / 20.0;
            var y = MotionCurves.SampleCubicBezier(ModeEase, t);
            Assert.True(y >= previous);
            previous = y;
            var inverted = MotionCurves.InvertCubicBezier(ModeEase, y);
            Assert.Equal(t, inverted, precision: 5);
        }
        // 起手快于对称曲线，落地柔和收尾。
        Assert.True(MotionCurves.SampleCubicBezier(ModeEase, 0.25) > 0.45);
        Assert.True(MotionCurves.InvertCubicBezier(ModeEase, 0.5) is > 0.15 and < 0.35);
    }

    [Fact]
    public void EpisodeScrollSkipsWhenItemAlreadyInSafeViewport()
    {
        var offset = MotionCurves.ComputeEpisodeScrollOffset(
            itemTop: 120, itemHeight: 38, currentOffset: 40, viewportHeight: 400, scrollableHeight: 1200);
        Assert.Null(offset);
    }

    [Fact]
    public void EpisodeScrollBringsOffscreenItemIntoUpperMiddleAndClamps()
    {
        var down = MotionCurves.ComputeEpisodeScrollOffset(
            itemTop: 800, itemHeight: 38, currentOffset: 0, viewportHeight: 400, scrollableHeight: 1200);
        Assert.NotNull(down);
        Assert.InRange(down.Value, 650, 680);

        var topClamped = MotionCurves.ComputeEpisodeScrollOffset(
            itemTop: 4, itemHeight: 38, currentOffset: 300, viewportHeight: 400, scrollableHeight: 1200);
        Assert.Equal(0, topClamped);

        var bottomClamped = MotionCurves.ComputeEpisodeScrollOffset(
            itemTop: 1520, itemHeight: 38, currentOffset: 0, viewportHeight: 400, scrollableHeight: 1200);
        Assert.Equal(1200, bottomClamped);
    }
}
