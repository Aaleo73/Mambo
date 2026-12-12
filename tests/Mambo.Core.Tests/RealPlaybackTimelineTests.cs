using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Mambo.Core.Contracts;
using Mambo.Core.Playback;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class RealPlaybackSessionTests
{
    [Fact]
    public async Task TimelinePublishesChaptersDuringSlowThumbnailFetchAndMapsWirePositionsToImages()
    {
        await using var harness = new Harness(entryCount: 2);
        var releaseFrames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queries = new ConcurrentQueue<string>();
        harness.Preparer.MediaSourceId = "source/1";
        harness.TimelineResponse = async (request, ct) =>
        {
            var uri = request.RequestUri!;
            queries.Enqueue(uri.PathAndQuery);
            if (uri.AbsolutePath.EndsWith("/ThumbnailSet", StringComparison.Ordinal))
            {
                await releaseFrames.Task.WaitAsync(ct);
                return TimelineJson("""{"Thumbnails":[{"PositionTicks":900,"ImageTag":"late"},null,{"PositionTicks":-1},{"ImageTag":"no-time"},{"PositionTicks":0,"ImageTag":"first"},{"PositionTicks":0,"ImageTag":"duplicate"}]}""");
            }
            return TimelineJson("""{"Chapters":[null,{"StartPositionTicks":45,"Name":"正片","ImageTag":"chapter-art"},{"StartPositionTicks":-2},{"Name":"无时间"},{"StartPositionTicks":0,"Name":"  "},{"StartPositionTicks":45,"Name":"重复"}]}""");
        };
        var session = await harness.StartPlayingAsync();
        await UntilAsync(() => !session.Snapshot.Timeline.Chapters.IsEmpty && queries.Count == 2 && harness.Engine.Loads.Count == 2);
        Assert.Contains("/Users/" + harness.Account.Secret.UserId + "/Items/entry-0?Fields=Chapters", queries);
        Assert.Contains("/Items/entry-0/ThumbnailSet?Width=320&MediaSourceId=source%2F1", queries);
        var chapters = session.Snapshot.Timeline.Chapters;
        Assert.Equal([0L, 45L], chapters.Select(chapter => chapter.StartTicks));
        Assert.Equal("第 5 章", chapters[0].Name);
        Assert.Null(chapters[0].Image);
        Assert.Equal(new ImageRef("entry-0", ImageKind.Chapter, "chapter-art", 1), chapters[1].Image);
        Assert.Empty(session.Snapshot.Timeline.Thumbnails);
        var token = TestContext.Current.CancellationToken;
        await session.SeekAsync(TimeSpan.FromSeconds(3), token);
        harness.Engine.Emit(new EngineEvent.PropertyChanged(EngineProperty.TimePosition, new MpvValue.Number(3)));
        await UntilAsync(() => session.Snapshot.PositionTicks == TimeSpan.FromSeconds(3).Ticks);
        releaseFrames.SetResult();
        await UntilAsync(() => !session.Snapshot.Timeline.Thumbnails.IsEmpty);
        var timeline = session.Snapshot.Timeline;
        Assert.Equal(chapters, timeline.Chapters);
        Assert.Equal([0L, 900L], timeline.Thumbnails.Select(thumb => thumb.StartTicks));
        Assert.Equal(new ImageRef("entry-0", ImageKind.Thumbnail, "first") { PositionTicks = 0, MediaSourceId = "source/1" }, timeline.Thumbnails[0].Image);
        Assert.Equal(900L, timeline.Thumbnails[1].Image.PositionTicks);
        Assert.Equal("late", timeline.Thumbnails[1].Image.Tag);
        Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimelineUnavailableEndpointDoesNotEndPlaybackOrSuppressOtherMetadata(bool chaptersAvailable)
    {
        await using var harness = new Harness();
        var expired = 0;
        var unavailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.AuthenticationExpired += _ => Interlocked.Increment(ref expired);
        harness.TimelineResponse = (request, _) =>
        {
            var chapterQuery = request.RequestUri!.Query == "?Fields=Chapters";
            if (chapterQuery != chaptersAvailable)
            {
                unavailable.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }
            return Task.FromResult(chapterQuery ? TimelineJson("""{"Chapters":[{"StartPositionTicks":0,"Name":"片头"}]}""") :
                TimelineJson("""{"Thumbnails":[{"PositionTicks":36,"ImageTag":"valid"}]}"""));
        };
        var session = await harness.StartPlayingAsync();
        await unavailable.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await UntilAsync(() => session.Snapshot.Timeline != PlaybackTimeline.Empty);
        var timeline = session.Snapshot.Timeline;
        if (chaptersAvailable) { Assert.Equal("片头", Assert.Single(timeline.Chapters).Name); Assert.Empty(timeline.Thumbnails); }
        else { Assert.Empty(timeline.Chapters); Assert.Equal(36, Assert.Single(timeline.Thumbnails).StartTicks); }
        Assert.Equal(PlayerPhase.Playing, session.Snapshot.Phase);
        await session.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, Volatile.Read(ref expired));
    }

    [Fact]
    public async Task TimelineIgnoresLatePreviousEpisodeAndCancelsOutstandingRequestsOnClose()
    {
        await using var harness = new Harness(entryCount: 2);
        var oldRequested = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRequested = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.TimelineResponse = async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Items/entry-0/ThumbnailSet")
            {
                oldRequested.TrySetResult(ct);
                await releaseOld.Task; // 旧服务器请求故意在 START_FILE 之后才返回。
                return TimelineJson("""{"Thumbnails":[{"PositionTicks":12,"ImageTag":"obsolete"}]}""");
            }
            if (path == "/Items/entry-1/ThumbnailSet")
            {
                nextRequested.TrySetResult(ct);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return TimelineJson(path.EndsWith("/entry-0", StringComparison.Ordinal) ?
                """{"Chapters":[{"StartPositionTicks":0,"Name":"上一集"}]}""" : """{"Chapters":[{"StartPositionTicks":42,"Name":"下一集"}]}""");
        };
        var token = TestContext.Current.CancellationToken;
        var session = await harness.StartAsync();
        try
        {
            await harness.ConfirmAsync(session);
            var oldToken = await oldRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await UntilAsync(() => !session.Snapshot.Timeline.Chapters.IsEmpty && harness.Engine.Loads.Count == 2);
            await session.NextAsync(token);
            await UntilAsync(() => session.Snapshot.Entry?.ItemId == "entry-1");
            Assert.True(oldToken.IsCancellationRequested);
            Assert.Equal(PlaybackTimeline.Empty, session.Snapshot.Timeline);
            releaseOld.SetResult();
            await harness.ConfirmAsync(session);
            var nextToken = await nextRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await UntilAsync(() => !session.Snapshot.Timeline.Chapters.IsEmpty);
            Assert.Equal("下一集", Assert.Single(session.Snapshot.Timeline.Chapters).Name);
            Assert.Empty(session.Snapshot.Timeline.Thumbnails);
            await session.CloseAsync(token);
            Assert.True(nextToken.IsCancellationRequested);
            Assert.Equal(PlaybackTimeline.Empty, session.Snapshot.Timeline);
        }
        finally { releaseOld.TrySetResult(); }
    }

    [Fact]
    public async Task TimelineRetryForSingleUnnamedSourceFetchesFreshChaptersAndDefaultThumbnailSet()
    {
        await using var harness = new Harness();
        harness.Preparer.MediaSourceId = null;
        var firstRequest = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thumbnailQueries = new ConcurrentQueue<string>();
        harness.TimelineResponse = async (request, ct) =>
        {
            if (request.RequestUri!.Query != "?Fields=Chapters")
            {
                thumbnailQueries.Enqueue(request.RequestUri.Query);
                return TimelineJson("""{"Thumbnails":[{"PositionTicks":0,"ImageTag":"default"}]}""");
            }
            if (firstRequest.TrySetResult(ct))
            {
                await releaseOld.Task;
                return TimelineJson("""{"Chapters":[{"StartPositionTicks":0,"Name":"旧版本"}]}""");
            }
            return TimelineJson("""{"Chapters":[{"StartPositionTicks":0,"Name":"新版本"}]}""");
        };
        var token = TestContext.Current.CancellationToken;
        var session = await harness.StartAsync();
        try
        {
            await harness.ConfirmAsync(session);
            var oldToken = await firstRequest.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            harness.Engine.Emit(new EngineEvent.Shutdown());
            await UntilAsync(() => session.Snapshot.Phase == PlayerPhase.Failed);
            Assert.True(oldToken.IsCancellationRequested);
            await session.RetryAsync(token);
            await UntilAsync(() => harness.Engines.Count == 2 && session.Snapshot.Phase == PlayerPhase.Opening);
            releaseOld.SetResult();
            await harness.ConfirmAsync(session);
            await UntilAsync(() => !session.Snapshot.Timeline.Chapters.IsEmpty && !session.Snapshot.Timeline.Thumbnails.IsEmpty);
            Assert.Equal("新版本", Assert.Single(session.Snapshot.Timeline.Chapters).Name);
            var image = Assert.Single(session.Snapshot.Timeline.Thumbnails).Image;
            Assert.Null(image.MediaSourceId);
            Assert.Equal("default", image.Tag);
            await session.CloseAsync(token);
            Assert.All(thumbnailQueries, query => Assert.Equal("?Width=320", query));
        }
        finally { releaseOld.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipleEditionsUseSelectedSourceOrFileChaptersNeverAnotherCutsMarkersOrImages(bool selectedChapters)
    {
        await using var harness = new Harness();
        harness.Preparer.OtherEdition = new() { Id = "other", Chapters = [new(0, "其他剪辑", "wrong")] };
        if (selectedChapters) harness.Preparer.SourceChapters = [new(50, "当前剪辑", "item-art")];
        var queries = new ConcurrentQueue<string>();
        harness.TimelineResponse = (request, _) =>
        {
            queries.Enqueue(request.RequestUri!.PathAndQuery);
            return Task.FromResult(request.RequestUri.Query == "?Fields=Chapters"
                ? TimelineJson("""{"Chapters":[{"StartPositionTicks":10,"Name":"条目默认剪辑"}]}""")
                : TimelineJson("""{"Thumbnails":[{"PositionTicks":0}]}"""));
        };
        var session = await harness.StartAsync();
        await harness.ConfirmAsync(session, [new(30, "内封章节", null)]);
        var expected = new PlaybackChapter(selectedChapters ? 50 : 30, selectedChapters ? "当前剪辑" : "内封章节", null);
        await UntilAsync(() => session.Snapshot.Timeline is { Thumbnails.Length: 1, Chapters: [var chapter] } && chapter == expected);
        Assert.Contains("MediaSourceId=source", Assert.Single(queries));
    }

    [Fact]
    public async Task ExternalPlaybackSkipsTimelineRequestsEvenAfterPlaybackConfirmation()
    {
        await using var harness = new Harness(engineKind: EngineKind.External);
        var requests = 0;
        harness.TimelineResponse = (_, _) => { Interlocked.Increment(ref requests); return Task.FromResult(TimelineJson("{}")); };
        var session = await harness.StartPlayingAsync();
        Assert.Equal(EngineKind.External, session.Snapshot.EngineKind);
        await session.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, Volatile.Read(ref requests));
    }

    private static HttpResponseMessage TimelineJson(string json) => new(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
