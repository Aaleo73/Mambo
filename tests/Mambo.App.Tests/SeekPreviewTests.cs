using Mambo.App.ViewModels;
using Mambo.Core.Contracts;
using Xunit;

namespace Mambo.App.Tests;

public sealed class SeekPreviewTests
{
    [Fact]
    public void KeyframeMustBelongToTheHoveredChapter()
    {
        const long second = TimeSpan.TicksPerSecond;
        var timeline = new PlaybackTimeline([new(0, "开场", null), new(10 * second, "正片", null)], []);
        FrameSource At(long ticks) => new(null, ticks, ChapterStart: SeekPreview.At(timeline, ticks, 60 * second, true).Chapter!.StartTicks);
        Assert.True(At(9 * second).Accepts(8 * second));
        Assert.False(At(11 * second).Accepts(8 * second));
        Assert.False(At(11 * second).Accepts(null));
        Assert.False(At(11 * second).Accepts(12 * second));
        Assert.True(At(11 * second).Accepts(10 * second));
        Assert.True(At(12 * second).Accepts(12 * second));
    }

    [Fact]
    public void UsesOnlyStartedChaptersAndFramesIncludingBoundaries()
    {
        var chapterImage = new ImageRef("item", ImageKind.Chapter, "tag", 1);
        var first = new ImageRef("item", ImageKind.Thumbnail, "shared") { PositionTicks = 15 };
        var second = first with { PositionTicks = 30 };
        var timeline = new PlaybackTimeline([new(5, "开场", chapterImage), new(20, "正片", null)],
            [new(15, first), new(30, second)]);

        Assert.Null(At(4).Chapter);
        Assert.Null(At(4).Thumbnail);
        Assert.Equal(chapterImage, At(5).Chapter?.Image);
        Assert.Null(At(5).Thumbnail);
        Assert.Equal(first, At(19).Thumbnail?.Image);
        Assert.Equal(timeline.Chapters[1], At(20).Chapter);
        Assert.Null(At(20).Thumbnail);
        Assert.Equal(second, At(30).Thumbnail?.Image);
        Assert.Equal(second, At(long.MaxValue).Thumbnail?.Image);
        Assert.Null(At(19).Neighbor(timeline, reverse: true));
        Assert.Equal(second, At(19).Neighbor(timeline, reverse: false)?.Image);
        Assert.Equal(first, At(30).Neighbor(timeline, reverse: true)?.Image);
        Assert.Null(At(30).Neighbor(timeline, reverse: false));

        SeekPreview At(long ticks) => SeekPreview.At(timeline, ticks, 40, canDecode: false);
    }

    [Fact]
    public void ChapterWithoutArtworkAndItemWithoutMetadataHaveNoServerFrame()
    {
        var chapter = new PlaybackChapter(0, "序章", null);
        var selection = SeekPreview.At(new([chapter], []), 0, 20, canDecode: false);
        Assert.Equal(chapter, selection.Chapter);
        Assert.Null(selection.Thumbnail);
        Assert.Null(selection.Bucket);
        Assert.Null(SeekPreview.At(PlaybackTimeline.Empty, 0, 0, canDecode: true).Bucket);
    }

    [Fact]
    public void ChapterArtAndSparseFramesAreMarkedEvenWhenVideoCannotFillTheGap()
    {
        const long second = TimeSpan.TicksPerSecond;
        var start = 5 * second + second / 2;
        var timeline = new PlaybackTimeline([new(start, "开场", new("item", ImageKind.Chapter, "cover"))],
            [new(15 * second, new("item", ImageKind.Thumbnail, "tag") { PositionTicks = 15 * second })]);
        SeekPreview At(long ticks, bool direct = true) => SeekPreview.At(timeline, ticks, 7200 * second, direct);

        Assert.Equal(start, At(start).Bucket);
        Assert.True(At(12 * second).IsApproximate);
        Assert.False(At(25 * second - 1).IsApproximate);
        Assert.True(At(25 * second).IsApproximate);
        Assert.Null(At(28 * second, false).Bucket);
        Assert.True(At(28 * second, false).IsApproximate);
        Assert.False(At(6 * second).CanBridge(5 * second, 7200 * second));
        Assert.True(At(21 * second).CanBridge(19 * second, 7200 * second));
        Assert.False(At(21 * second).CanBridge(22 * second, 7200 * second));
        Assert.False(At(210 * second).CanBridge(19 * second, 7200 * second));
    }

    [Fact]
    public void NewKeyframeWithinTheSameSecondDoesNotDisplayThePreviousScene()
    {
        const long second = TimeSpan.TicksPerSecond;
        var target = SeekPreview.At(PlaybackTimeline.Empty, 7 * second, 7200 * second, true);
        var before = target.ForSample(7 * second, 4, null);
        var after = target.ForSample(7 * second + second / 2, 5, before);
        Assert.Equal(7 * second + second / 2, after.Bucket);
        Assert.Equal(after, target.ForSample(7 * second + second * 3 / 4, 5, after));
    }

    [Fact]
    public void ReversingAcrossSecondsUsesTheSameVerifiedPictureButNeverAnotherChapterOrFailedSample()
    {
        const long second = TimeSpan.TicksPerSecond;
        var loaded = new FrameSource(null, 15 * second, SampleId: 0, ChapterStart: 10 * second);
        var earlier = new FrameSource(null, 11 * second, SampleId: 0, ChapterStart: 10 * second);
        Assert.True(loaded.Matches(earlier));
        Assert.True(earlier.Matches(loaded));
        Assert.False(loaded.Matches(earlier with { SampleId = 1 }));
        Assert.False(loaded.Matches(earlier with { ChapterStart = 0 }));
        Assert.False(loaded.Matches(earlier with { SampleId = null }));
        Assert.False(loaded.Matches(earlier with { Image = new("item", ImageKind.Thumbnail, "thumb") }));
        var ordinary = loaded with { SampleId = null };
        Assert.True(ordinary.Matches(loaded));
        Assert.False(ordinary.Matches(earlier));
    }

    [Fact]
    public void SmallPointerMovesShareAFrameAndSpacingScalesWithLength()
    {
        const long second = TimeSpan.TicksPerSecond;
        var shortClip = 60 * second;
        var movie = 7200 * second;
        Assert.Equal(10 * second, SeekPreview.FrameBucket(10 * second + second / 5, shortClip));
        Assert.Equal(10 * second + second / 4, SeekPreview.FrameBucket(10 * second + second / 4, shortClip));
        Assert.Equal(14 * second, SeekPreview.FrameBucket(14 * second + second / 2, movie));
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
