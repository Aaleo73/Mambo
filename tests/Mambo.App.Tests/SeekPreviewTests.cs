using Mambo.App.ViewModels;
using Mambo.Core.Contracts;
using Xunit;

namespace Mambo.App.Tests;

public sealed class SeekPreviewTests
{
    [Fact]
    public void UsesOnlyStartedChaptersAndFramesIncludingBoundaries()
    {
        var chapterImage = new ImageRef("item", ImageKind.Chapter, "tag", 1);
        var first = new ImageRef("item", ImageKind.Thumbnail, "shared") { PositionTicks = 15 };
        var second = first with { PositionTicks = 30 };
        var timeline = new PlaybackTimeline([new(5, "开场", chapterImage), new(20, "正片", null)],
            [new(15, first), new(30, second)]);

        Assert.Equal((null, (ImageRef?)null), SeekPreview.At(timeline, 4));
        Assert.Equal((timeline.Chapters[0], chapterImage), SeekPreview.At(timeline, 5));
        Assert.Equal((timeline.Chapters[0], first), SeekPreview.At(timeline, 19));
        Assert.Equal((timeline.Chapters[1], first), SeekPreview.At(timeline, 20));
        Assert.Equal((timeline.Chapters[1], second), SeekPreview.At(timeline, 30));
        Assert.Equal((timeline.Chapters[1], second), SeekPreview.At(timeline, long.MaxValue));
    }

    [Fact]
    public void ChapterWithoutArtworkAndItemWithoutMetadataHaveNoServerFrame()
    {
        var chapter = new PlaybackChapter(0, "序章", null);
        Assert.Equal((chapter, (ImageRef?)null), SeekPreview.At(new([chapter], []), 0));
        Assert.Equal((null, (ImageRef?)null), SeekPreview.At(PlaybackTimeline.Empty, 0));
    }

    [Fact]
    public void SmallPointerMovesShareAFrameAndSpacingScalesWithLength()
    {
        const long second = TimeSpan.TicksPerSecond;
        var shortClip = 60 * second;
        var movie = 7200 * second;
        Assert.Equal(10 * second, SeekPreview.FrameBucket(10 * second + second / 5, shortClip));
        Assert.Equal(10 * second + second / 4, SeekPreview.FrameBucket(10 * second + second / 4, shortClip));
        Assert.Equal(10 * second, SeekPreview.FrameBucket(14 * second, movie));
        Assert.Equal(15 * second, SeekPreview.FrameBucket(15 * second, movie));
    }

    [Fact]
    public void RightEdgeSamplesInsideTheLastBucketEvenForVeryShortClips()
    {
        const long duration = 2 * TimeSpan.TicksPerHour;
        var last = SeekPreview.FrameBucket(duration, duration);
        Assert.InRange(last, duration - TimeSpan.TicksPerSecond, duration - 1);
        Assert.Equal(last, SeekPreview.FrameBucket(long.MaxValue, duration));
        Assert.Equal(last, SeekPreview.FrameBucket(last, duration));
        Assert.Equal(0, SeekPreview.FrameBucket(duration, 1));
        Assert.Equal(0, SeekPreview.FrameBucket(-1, duration));
    }
}
