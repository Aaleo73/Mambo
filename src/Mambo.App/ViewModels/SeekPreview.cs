using System.Collections.Immutable;
using Mambo.Core.Contracts;

namespace Mambo.App.ViewModels;

// 时间文字使用指针位置；画面按当前条目、章节及真实取样匹配。只有验证成功的关键帧才可跨秒复用。
internal readonly record struct FrameSource(ImageRef? Image, long Ticks, int PixelWidth = 0, int? SampleId = null,
    long ChapterStart = 0, long? SampleTicks = null)
{
    internal bool Accepts(long? actual) => actual is long value ? value >= ChapterStart && value <= Ticks : ChapterStart == 0;

    internal bool Matches(FrameSource other) => Image is null && other.Image is null
        ? ChapterStart == other.ChapterStart && (Ticks == other.Ticks || SampleId is not null && SampleId == other.SampleId)
        : this == other;
}

internal readonly record struct SeekPreview(PlaybackChapter? Chapter, PlaybackThumbnail? Thumbnail, int ThumbnailIndex,
    long? Bucket, bool IsApproximate)
{
    private (int Id, long? Bucket)? sample { get; init; }

    // 同一分桶内继续移动时只更新时钟；真正跨过关键帧时立即切换，即使秒数没变。
    internal SeekPreview ForSample(long ticks, int id, SeekPreview? previous)
    {
        var key = (id, Bucket);
        return this with
        {
            sample = key,
            Bucket = previous is { } last && last.Chapter == Chapter && last.sample == key ? last.Bucket : ticks,
        };
    }

    internal static SeekPreview At(PlaybackTimeline timeline, long ticks, long duration, bool canDecode)
    {
        var chapterIndex = IndexAtOrBefore(timeline.Chapters, ticks, static value => value.StartTicks);
        var chapter = chapterIndex < 0 ? null : timeline.Chapters[chapterIndex];
        var start = chapter?.StartTicks ?? 0;
        var index = IndexAtOrBefore(timeline.Thumbnails, ticks, static value => value.StartTicks);
        // 不提前展示下一张，也不把上一章的最后一张图当成新章节的画面。
        var thumbnail = index >= 0 && timeline.Thumbnails[index].StartTicks >= start ? timeline.Thumbnails[index] : null;
        long? bucket = canDecode && duration > start ? Math.Max(start, FrameBucket(ticks, duration)) : null;
        // 图是否过旧与片源能否补帧无关：转码等不能补帧的情况也要标明参考画面。
        var approximate = thumbnail is null ? chapter?.Image is not null : ticks - thumbnail.StartTicks >= 10 * TimeSpan.TicksPerSecond;
        return new(chapter, thumbnail, index, bucket, approximate);
    }

    internal PlaybackThumbnail? Neighbor(PlaybackTimeline timeline, bool reverse)
    {
        var index = ThumbnailIndex + (reverse ? -1 : 1);
        return Thumbnail is not null && (uint)index < (uint)timeline.Thumbnails.Length ? timeline.Thumbnails[index] : null;
    }

    // 等候当前帧期间可沿用同一章内的近邻，不能跨章、跨大段跳转或提前显示尚未到达的场景。
    internal bool CanBridge(long sample, long duration)
    {
        var target = Bucket ?? Thumbnail?.StartTicks;
        return target is long ticks && sample >= (Chapter?.StartTicks ?? 0) && sample <= ticks &&
            ticks - sample <= Math.Clamp(duration / 40, TimeSpan.TicksPerSecond, 45 * TimeSpan.TicksPerSecond);
    }

    // 时间文字和章节仍使用精确指针位置。仅独立解码取样分桶，片尾留一点可解码余量。
    internal static long FrameBucket(long ticks, long duration)
    {
        const long quarterSecond = TimeSpan.TicksPerSecond / 4;
        var last = Math.Max(0, Math.Max(0, duration) - TimeSpan.TicksPerMillisecond * 100);
        if (ticks >= last) return last;
        var step = quarterSecond * Math.Clamp(duration / 900 / quarterSecond, 1, 4);
        return Math.Max(0, ticks) / step * step;
    }

    private static int IndexAtOrBefore<T>(ImmutableArray<T> sorted, long ticks, Func<T, long> start) where T : class
    {
        var lo = 0;
        var hi = sorted.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (start(sorted[mid]) <= ticks) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }
}
