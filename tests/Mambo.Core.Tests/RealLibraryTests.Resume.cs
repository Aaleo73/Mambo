using System.Collections.Concurrent;
using System.Net;
using Mambo.Core.Contracts;
using Mambo.Core.Networking;
using Mambo.Core.Reliability;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class RealLibraryTests
{
    private static EmbyItem ResumeEpisode(string id, string series, int index = 1) =>
        Episode(id, series, index) with
        {
            SeriesName = series,
            ImageTags = new() { ["Primary"] = "still" },
            UserData = new() { PlaybackPositionTicks = TimeSpan.FromMinutes(10).Ticks },
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteResumeRowsOnlyRequestTheLeanList(bool home)
    {
        var token = TestContext.Current.CancellationToken;
        var calls = new ConcurrentQueue<Dictionary<string, string>>();
        var rows = Enumerable.Range(0, 16).Select(i => ResumeEpisode($"e{i}", $"s{i}")).ToArray();
        using var h = new LibraryHarness((request, _) =>
        {
            calls.Enqueue(Parameters(request));
            return Task.FromResult(Items(rows, rows.Length));
        });
        if (home)
        {
            using var query = h.Library.ObserveContinueWatching(token);
            await UntilAsync(() => query.IsInitialized || query.Error is not null, h.Scheduler);
            Assert.Null(query.Error);
            Verify(query.Current);
        }
        else
        {
            using var query = h.Library.ObserveRecent(scopeToken: token);
            await InitializedAsync(query);
            Assert.Null(query.Error);
            Verify(query.Items);
        }
        var call = Assert.Single(calls);
        Assert.Equal("IsResumable", call["Filters"]);
        Assert.Equal(home ? "16" : "120", call["Limit"]);
        Assert.DoesNotContain("MediaSources", call["Fields"], StringComparison.Ordinal);
        Assert.Contains("RunTimeTicks", call["Fields"], StringComparison.Ordinal);
        Assert.Contains("MediaSources", EmbyApi.DetailFields, StringComparison.Ordinal);

        void Verify(IReadOnlyList<MediaItem> result)
        {
            Assert.Equal(rows.Select(row => row.Id), result.Select(row => row.Id));
            Assert.All(result, card =>
            {
                Assert.NotNull(card.SeriesName);
                Assert.Contains(new ImageRef(card.Id, ImageKind.Primary, "still"), card.Images);
                Assert.Equal(TimeSpan.FromMinutes(10).Ticks, card.UserData.PlaybackPositionTicks);
            });
        }
    }

    [Fact]
    public async Task ContinueWatchingSkipsInvalidAndDuplicateEpisodesBeforeOptionalLookups()
    {
        var token = TestContext.Current.CancellationToken;
        var parents = new ConcurrentQueue<string>();
        var rows = new[]
        {
            ResumeEpisode("done", "same") with { SeriesName = null, UserData = new() { Played = true } },
            ResumeEpisode("first", "same"),
            ResumeEpisode("duplicate", "same", 2) with { ImageTags = null },
            ResumeEpisode("empty", "unused") with { SeriesName = null, UserData = null },
            ResumeEpisode("fallback", "other") with { SeriesName = null, ImageTags = null },
        };
        using var h = new LibraryHarness((request, _) =>
        {
            var segment = request.RequestUri!.Segments.Last();
            if (segment == "Items") return Task.FromResult(Items(rows, rows.Length));
            parents.Enqueue(segment);
            return Task.FromResult(Item(new() { Id = segment, Type = "Series", Name = "父级名称", ImageTags = new() { ["Thumb"] = "wide" } }));
        });
        using var query = h.Library.ObserveContinueWatching(token);
        await UntilAsync(() => query.IsInitialized || query.Error is not null, h.Scheduler);
        Assert.Null(query.Error);
        Assert.Equal("other", Assert.Single(parents));
        Assert.Equal(["first", "fallback"], query.Current.Select(row => row.Id));
        Assert.Equal("父级名称", query.Current[1].SeriesName);
        Assert.Contains(new ImageRef("other", ImageKind.Thumb, "wide"), query.Current[1].Images);
    }

    [Fact]
    public async Task RecentKeepsExistingCardsWhenSeriesIsMissingAndUsesRawPagingOffset()
    {
        var token = TestContext.Current.CancellationToken;
        var calls = new ConcurrentQueue<string>();
        var first = ResumeEpisode("one", "missing") with { ImageTags = null };
        var second = ResumeEpisode("two", "missing", 2) with { SeriesName = null };
        using var h = new LibraryHarness((request, _) =>
        {
            var p = Parameters(request);
            if (!p.TryGetValue("StartIndex", out var start))
            {
                calls.Enqueue("parent");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            calls.Enqueue(start);
            return Task.FromResult(Items(start == "0" ? [first, second] : [first, ResumeEpisode("three", "other")], 4));
        });
        using var query = h.Library.ObserveRecent(2, token);
        await InitializedAsync(query);
        Assert.Null(query.Error);
        Assert.Equal("missing", query.Items[0].SeriesName);
        Assert.Contains(new ImageRef("two", ImageKind.Primary, "still"), query.Items[1].Images);
        await query.LoadMoreAsync(token);
        Assert.Equal(["one", "two", "three"], query.Items.Select(item => item.Id));
        Assert.Equal(["0", "parent", "2"], calls);
        Assert.False(query.HasMore);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task OptionalSeriesLookupOnlyPropagatesAuthenticationErrors(HttpStatusCode status, bool authError)
    {
        using var h = new LibraryHarness((request, _) => Task.FromResult(request.RequestUri!.Segments.Last() == "Items"
            ? Items([ResumeEpisode("one", "series") with { SeriesName = null }], 1)
            : new HttpResponseMessage(status)));
        using var query = h.Library.ObserveContinueWatching(TestContext.Current.CancellationToken);
        await UntilAsync(() => query.IsInitialized || query.Error is not null, h.Scheduler);
        if (authError)
        {
            Assert.Equal(AppErrorKind.Auth, query.Error?.Kind);
            Assert.False(query.IsInitialized);
        }
        else
        {
            Assert.Null(query.Error);
            Assert.Equal("one", Assert.Single(query.Current).Id);
        }
    }

    [Fact]
    public async Task CancellingResumePageDoesNotPublishPartialSeriesCards()
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new LibraryHarness(async (request, ct) =>
        {
            if (request.RequestUri!.Segments.Last() == "Items")
                return Items([ResumeEpisode("one", "series") with { SeriesName = null }], 1);
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { cancelled.TrySetResult(); }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var query = h.Library.ObserveContinueWatching(scope.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        scope.Cancel();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        h.Scheduler.Drain();
        Assert.False(query.IsInitialized);
        Assert.Null(query.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoveFromRecentCannotOvertakeUndeliveredStop(bool recovered)
    {
        var token = TestContext.Current.CancellationToken;
        var calls = new ConcurrentQueue<string>();
        var online = false;
        using var h = new LibraryHarness((request, _) =>
        {
            calls.Enqueue(request.RequestUri!.Segments.Last());
            return Task.FromResult(request.Method == HttpMethod.Delete
                ? UserData(new() { PlaybackPositionTicks = 0, Played = false })
                : new HttpResponseMessage(online ? HttpStatusCode.NoContent : HttpStatusCode.ServiceUnavailable));
        });
        var account = h.Accounts.Current!;
        await h.Outbox.QueueAsync(new StopReportRecord(account.Secret.ServerId, account.Address.Uri.AbsoluteUri,
            account.Secret.UserId, Guid.NewGuid().ToString("N"), "film", 1, TimeSpan.FromMinutes(10).Ticks), token);
        await h.Outbox.FlushAsync(account, TimeSpan.FromSeconds(3), token);
        Assert.Single(h.Outbox.Snapshot);
        online = recovered;
        if (recovered)
        {
            await h.Library.RemoveFromRecentAsync("film", token);
            Assert.Empty(h.Outbox.Snapshot);
            await h.Outbox.FlushAsync(account, TimeSpan.FromSeconds(3), token);
            Assert.Equal(["Stopped", "Stopped", "film"], calls);
        }
        else
        {
            var error = await Assert.ThrowsAsync<AppException>(() => h.Library.RemoveFromRecentAsync("film", token));
            Assert.Equal("playback.sync_pending", error.Error.Code);
            Assert.True(error.Error.Retryable);
            Assert.Single(h.Outbox.Snapshot);
            Assert.Equal(["Stopped", "Stopped"], calls);
        }
    }
}
