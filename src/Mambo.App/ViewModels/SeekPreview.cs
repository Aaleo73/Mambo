using System.Collections.Immutable;
using Mambo.Core.Contracts;

namespace Mambo.App.ViewModels;

internal static class SeekPreview
{
    // 预览属于已开始的时间段；第一张图之前不提前显示未来场景。
    internal static (PlaybackChapter? Chapter, ImageRef? Frame) At(PlaybackTimeline timeline, long ticks)
    {
        var chapter = AtOrBefore(timeline.Chapters, ticks, static value => value.StartTicks);
        var thumbnail = AtOrBefore(timeline.Thumbnails, ticks, static value => value.StartTicks);
        return (chapter, thumbnail?.Image ?? chapter?.Image);
    }

    // 时间文字和章节仍使用精确指针位置。仅独立解码取样分桶，片尾留一点可解码余量。
    internal static long FrameBucket(long ticks, long duration)
    {
        const long quarterSecond = TimeSpan.TicksPerSecond / 4;
        var last = Math.Max(0, Math.Max(0, duration) - TimeSpan.TicksPerMillisecond * 100);
        if (ticks >= last) return last;
        var step = quarterSecond * Math.Clamp(duration / 900 / quarterSecond, 1, 20);
        return Math.Max(0, ticks) / step * step;
    }

    private static T? AtOrBefore<T>(ImmutableArray<T> sorted, long ticks, Func<T, long> start) where T : class
    {
        var lo = 0;
        var hi = sorted.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (start(sorted[mid]) <= ticks) lo = mid + 1;
            else hi = mid;
        }
        return lo == 0 ? null : sorted[lo - 1];
    }
}
