using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using Mambo.Core.Contracts;
using Mambo.Core.Data;
using Mambo.Core.Networking;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class RealLibraryTests
{
    private static EmbyItem ProgressMovie(string id, long position) => Movie(id) with
    {
        UserData = new() { PlaybackPositionTicks = position, Played = false, PlayCount = 3 },
    };

    private static HttpResponseMessage LatestItems(params EmbyItem[] items) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(items, EmbyJsonContext.Default.EmbyItemArray)),
    };

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 88)]
    [InlineData(true, 0)]
    [InlineData(true, 88)]
    public async Task ProgressReconcilesAllCardsWhileKeepingBothDeepLibrariesAndRawCursor(bool clear, int index)
    {
        var token = TestContext.Current.CancellationToken;
        var position = 10L;
        var id = "a" + index;
        var details = 0;
        var latestReads = 0;
        var requests = new ConcurrentQueue<(string Library, int Offset)>();
        using var harness = new LibraryHarness((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Delete)
            {
                Volatile.Write(ref position, 0);
                return Task.FromResult(UserData(new() { PlaybackPositionTicks = 0 }));
            }
            if (path.EndsWith("/Views", StringComparison.Ordinal)) return Task.FromResult(Items([View("a", "movies"), View("b", "movies")]));
            var movie = ProgressMovie(id, Volatile.Read(ref position));
            if (path.EndsWith("/Items/" + id, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref details);
                return Task.FromResult(Item(movie));
            }
            if (path.EndsWith("/Latest", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref latestReads);
                return Task.FromResult(LatestItems(movie));
            }
            var args = Parameters(request);
            var offset = int.Parse(args["StartIndex"], CultureInfo.InvariantCulture);
            if (args.ContainsKey("SearchTerm"))
            {
                requests.Enqueue(("search", offset));
                return Task.FromResult(Items(offset == 0 ? [Movie("other")] : [movie], 2));
            }
            var library = args["ParentId"];
            requests.Enqueue((library, offset));
            var count = offset switch { 120 => 10, 130 => 1, _ => 60 };
            return Task.FromResult(Items(Enumerable.Range(offset, count).Select(i => library + i == id ? movie : Movie(library + i)).ToArray(), 131));
        });
        using var a = harness.Library.ObserveLibrary("a", new(), 60, token);
        using var b = harness.Library.ObserveLibrary("b", new(), 60, token);
        using var search = harness.Library.ObserveSearch("movie", 1, token);
        using var latest = harness.Library.ObserveLatest("a", token);
        using var detail = harness.Library.ObserveDetail(id, token);
        await UntilAsync(() => detail.IsInitialized && latest.IsInitialized);
        await InitializedAsync(search);
        await search.LoadMoreAsync(token);
        foreach (var library in new[] { a, b })
        {
            await InitializedAsync(library);
            await library.LoadMoreAsync(token);
            await library.LoadMoreAsync(token);
            Assert.Equal(130, library.Items.Length);
        }
        harness.Scheduler.Drain();
        var before = a.ItemsSnapshot;
        var unrelated = b.ItemsSnapshot;
        var searchBefore = search.ItemsSnapshot;
        requests.Clear();
        if (clear) await harness.Library.RemoveFromRecentAsync(id, token);
        else
        {
            Volatile.Write(ref position, 20);
            harness.Messenger.Send(new PlaybackStopped(id));
        }
        var expected = clear ? 0L : 20L;
        await UntilAsync(() => latest.Current[0].UserData.PlaybackPositionTicks == expected &&
            a.Items[index].UserData.PlaybackPositionTicks == expected && detail.Current?.UserData.PlaybackPositionTicks == expected, harness.Scheduler);
        harness.Scheduler.Drain();
        Assert.Equal(130, a.Items.Length);
        Assert.True(a.HasMore);
        Assert.Equal(131, a.TotalCount);
        Assert.Equal(before.Generation + 1, a.ItemsSnapshot.Generation);
        Assert.Same(before.Items[1], a.Items[1]);
        Assert.Equal(unrelated, b.ItemsSnapshot);
        Assert.Equal(searchBefore.Generation + 1, search.ItemsSnapshot.Generation);
        Assert.Equal(2, search.Items.Length);
        Assert.Equal(expected, search.Items[1].UserData.PlaybackPositionTicks);
        Assert.Equal(3, a.Items[index].UserData.PlayCount);
        Assert.Equal(2, details);
        Assert.Equal(1, latestReads);
        Assert.Empty(requests);

        await harness.Cache.FlushAsync(token);
        var saved = new QueryPersistence(harness.Paths).Load(harness.Accounts.Current!.Scope);
        Assert.Equal(expected, Assert.Single(saved["latest|a"].Items).UserData.PlaybackPositionTicks);
        if (index == 0)
            Assert.Equal(expected, saved.Single(pair => pair.Key.StartsWith("library-first|a|", StringComparison.Ordinal))
                .Value.Items[0].UserData.PlaybackPositionTicks);
        using var again = harness.Library.ObserveSearch("movie", 1, token);
        await InitializedAsync(again);
        Assert.Single(again.Items);
        await a.LoadMoreAsync(token);
        Assert.Equal(("a", 130), Assert.Single(requests));
        Assert.Equal(131, a.Items.Length);
        Assert.False(a.HasMore);
        await a.RefreshAsync(token);
        Assert.Equal(60, a.Items.Length);
    }

    [Fact]
    public async Task ProgressPatchesUnobservedSnapshotsWithoutRenewingFreshness()
    {
        var token = TestContext.Current.CancellationToken;
        var detailReads = 0;
        using var harness = new LibraryHarness((_, _) =>
        {
            Interlocked.Increment(ref detailReads);
            return Task.FromResult(Item(ProgressMovie("target", 20)));
        });
        var scope = harness.Accounts.Current!.Scope;
        var persistence = new QueryPersistence(harness.Paths);
        var updatedAt = DateTimeOffset.UtcNow.AddSeconds(-12);
        var movie = EmbyMapper.Item(ProgressMovie("target", 10))!;
        await persistence.SaveAsync(scope, new()
        {
            ["latest|a"] = new() { Kind = "items", Items = [movie], UpdatedAt = updatedAt },
            ["library-first|a|test"] = new() { Kind = "page", Items = [movie], UpdatedAt = updatedAt, NextOffset = 42, HasMore = true },
            ["continue|"] = new() { Kind = "items", Items = [movie], UpdatedAt = updatedAt },
        }, token);
        harness.Cache.Preload(scope);
        harness.Messenger.Send(new PlaybackStopped("target") { IsConfirmed = false });
        Assert.Equal(0, detailReads);
        harness.Messenger.Send(new PlaybackStopped("target") { RefreshMissingParents = true });
        await UntilAsync(() => detailReads == 1, harness.Scheduler);
        await harness.Cache.FlushAsync(token);
        var saved = persistence.Load(scope);
        Assert.DoesNotContain("continue|", saved.Keys);
        Assert.Equal(42, saved["library-first|a|test"].NextOffset);
        Assert.All(saved.Values, value =>
        {
            Assert.Equal(updatedAt, value.UpdatedAt);
            Assert.Equal(20, Assert.Single(value.Items).UserData.PlaybackPositionTicks);
        });
        using var restored = new QueryCache(harness.Scheduler, persistence);
        using var latest = restored.Observe<System.Collections.Immutable.ImmutableArray<MediaItem>>(
            new(scope, "latest", "a"), harness.Accounts.Current!, _ => throw new InvalidOperationException(), scopeToken: token);
        Assert.Null(latest.Error);
        Assert.Equal(20, Assert.Single(latest.Current).UserData.PlaybackPositionTicks);
    }

    [Fact]
    public async Task ProgressUpdatesFilteredCardsAndReusedScanWithoutAnotherWalk()
    {
        var token = TestContext.Current.CancellationToken;
        var reads = 0;
        using var harness = new LibraryHarness((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Views", StringComparison.Ordinal)) return Task.FromResult(Items([View("a", "movies")]));
            if (path.EndsWith("/Items/target", StringComparison.Ordinal)) return Task.FromResult(Item(ProgressMovie("target", 20)));
            Interlocked.Increment(ref reads);
            var rows = new[] { Movie("other"), Movie("first") with { Genres = ["剧情"] },
                ProgressMovie("target", 10) with { Genres = ["剧情"], ProductionYear = 2001 } };
            return Task.FromResult(Items(rows.Take(int.Parse(Parameters(request)["Limit"], CultureInfo.InvariantCulture)).ToArray(), rows.Length));
        });
        using var filtered = harness.Library.ObserveLibrary("a", new() { Genres = ["剧情"] }, 1, token);
        await InitializedAsync(filtered);
        await filtered.LoadMoreAsync(token);
        Assert.Equal(2, filtered.Items.Length);
        Assert.Equal(2, reads);
        harness.Messenger.Send(new PlaybackStopped("target"));
        await UntilAsync(() => filtered.Items[1].UserData.PlaybackPositionTicks == 20, harness.Scheduler);
        using var otherFilter = harness.Library.ObserveLibrary("a", new() { Years = [2001] }, scopeToken: token);
        await InitializedAsync(otherFilter);
        Assert.Equal(20, Assert.Single(otherFilter.Items).UserData.PlaybackPositionTicks);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task ProgressReconcilesPendingAppendAndDelayedHomeResponseBeforeSaving()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = 0;
        using var harness = new LibraryHarness(async (request, cancellationToken) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Items/target", StringComparison.Ordinal)) return Item(ProgressMovie("target", 30));
            var latest = path.EndsWith("/Latest", StringComparison.Ordinal);
            if (!latest && Parameters(request)["StartIndex"] == "0") return Items([Movie("first")], 2);
            Interlocked.Increment(ref pending);
            await release.Task.WaitAsync(cancellationToken);
            return latest ? LatestItems(ProgressMovie("target", 10)) : Items([ProgressMovie("target", 10)], 2);
        });
        using var latest = harness.Library.ObserveLatest("a", token);
        using var search = harness.Library.ObserveSearch("movie", 1, token);
        using var detail = harness.Library.ObserveDetail("target", token);
        await InitializedAsync(search);
        var append = search.LoadMoreAsync(token);
        await UntilAsync(() => Volatile.Read(ref pending) == 2);
        harness.Messenger.Send(new PlaybackStopped("target"));
        await UntilAsync(() => !detail.IsRefreshing && detail.Current?.UserData.PlaybackPositionTicks == 30, harness.Scheduler);
        release.SetResult();
        await append;
        await UntilAsync(() => latest.IsInitialized);
        Assert.Equal(30, search.Items[1].UserData.PlaybackPositionTicks);
        Assert.Equal(30, Assert.Single(latest.Current).UserData.PlaybackPositionTicks);
        await harness.Cache.FlushAsync(token);
        var saved = new QueryPersistence(harness.Paths).Load(harness.Accounts.Current!.Scope);
        Assert.Equal(30, Assert.Single(saved["latest|a"].Items).UserData.PlaybackPositionTicks);
    }

    [Fact]
    public async Task UnconfirmedStopDoesNotInterruptAnInitialDetailRead()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        using var harness = new LibraryHarness(async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref reads);
            await release.Task.WaitAsync(cancellationToken);
            return Item(ProgressMovie("target", 10));
        });
        using var detail = harness.Library.ObserveDetail("target", token);
        harness.Messenger.Send(new PlaybackStopped("target") { IsConfirmed = false });
        Assert.True(detail.IsRefreshing);
        release.SetResult();
        await UntilAsync(() => detail.IsInitialized, harness.Scheduler);
        Assert.Equal(1, reads);
        Assert.Equal(10, detail.Current!.UserData.PlaybackPositionTicks);
    }

    [Fact]
    public async Task DelayedStopReadCannotRestoreClearedProgressOrChangeAnotherAccount()
    {
        var token = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new LibraryHarness(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Delete) return UserData(new() { PlaybackPositionTicks = 0 });
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Latest", StringComparison.Ordinal))
                return LatestItems(ProgressMovie("target", path.Contains("old-user", StringComparison.Ordinal) ? 10 : 70));
            using var watch = cancellationToken.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await release.Task;
            finished.TrySetResult();
            return Item(ProgressMovie("target", 30));
        });
        using var latest = harness.Library.ObserveLatest("a", token);
        await UntilAsync(() => latest.IsInitialized);
        harness.Messenger.Send(new PlaybackStopped("target"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
        await harness.Library.RemoveFromRecentAsync("target", token);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.Equal(0, Assert.Single(latest.Current).UserData.PlaybackPositionTicks);
        harness.Accounts.Set(LibraryHarness.NewAccount("next-user"));
        using var next = harness.Library.ObserveLatest("a", token);
        await UntilAsync(() => next.IsInitialized);
        release.TrySetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
        harness.Scheduler.Drain();
        Assert.Equal(0, Assert.Single(latest.Current).UserData.PlaybackPositionTicks);
        Assert.Equal(70, Assert.Single(next.Current).UserData.PlaybackPositionTicks);
    }

    [Theory]
    [InlineData("wrong-id")]
    [InlineData("missing-user-data")]
    [InlineData("missing-position")]
    public async Task IncompleteReadBackNeverClearsKnownProgress(string failure)
    {
        var token = TestContext.Current.CancellationToken;
        var reads = 0;
        using var harness = new LibraryHarness((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/Latest", StringComparison.Ordinal))
                return Task.FromResult(LatestItems(ProgressMovie("target", 10)));
            if (++reads == 1) return Task.FromResult(Item(ProgressMovie("target", 10)));
            return Task.FromResult(Item(failure switch
            {
                "wrong-id" => ProgressMovie("other", 30),
                "missing-user-data" => Movie("target"),
                _ => Movie("target") with { UserData = new() { Played = true } },
            }));
        });
        using var latest = harness.Library.ObserveLatest("a", token);
        using var detail = harness.Library.ObserveDetail("target", token);
        await UntilAsync(() => latest.IsInitialized && detail.IsInitialized);
        harness.Messenger.Send(new PlaybackStopped("target"));
        await UntilAsync(() => reads == 2 && !detail.IsRefreshing, harness.Scheduler);
        Assert.Equal("target", detail.Current!.Id);
        Assert.Equal(10, detail.Current.UserData.PlaybackPositionTicks);
        Assert.Equal(10, Assert.Single(latest.Current).UserData.PlaybackPositionTicks);
    }

    [Fact]
    public async Task EpisodeAndFoldedSearchUseDifferentProgressAndKeepPagedSeason()
    {
        var token = TestContext.Current.CancellationToken;
        var seasonReads = 0;
        using var harness = new LibraryHarness((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Items/e2", StringComparison.Ordinal))
                return Task.FromResult(Item(Episode("e2", "series", 2) with { UserData = new() { PlaybackPositionTicks = 20 } }));
            if (path.EndsWith("/Items/series", StringComparison.Ordinal))
                return Task.FromResult(Item(ProgressMovie("series", 70) with { Type = "Series" }));
            var args = Parameters(request);
            if (args.ContainsKey("SearchTerm")) return Task.FromResult(Items([Episode("e2", "series", 2)], 1));
            Interlocked.Increment(ref seasonReads);
            var number = 1 + int.Parse(args["StartIndex"], CultureInfo.InvariantCulture);
            return Task.FromResult(Items([Episode("e" + number, "series", number)], 3));
        });
        using var search = harness.Library.ObserveSearch("show", 1, token);
        using var episodes = harness.Library.ObserveEpisodes("season", 1, token);
        await InitializedAsync(search);
        await InitializedAsync(episodes);
        await episodes.LoadMoreAsync(token);
        harness.Messenger.Send(new PlaybackStopped("e2", "series", "season"));
        await UntilAsync(() => search.Items[0].UserData.PlaybackPositionTicks == 70, harness.Scheduler);
        harness.Scheduler.Drain();
        Assert.Equal("series", Assert.Single(search.Items).Id);
        Assert.Equal(20, episodes.Items[1].UserData.PlaybackPositionTicks);
        Assert.Equal(2, seasonReads);
        await episodes.LoadMoreAsync(token);
        Assert.Equal(["e1", "e2", "e3"], episodes.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task OptionalParentFailureStillPublishesEpisodeProgress()
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = new LibraryHarness((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Items/series", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (path.EndsWith("/Items/e1", StringComparison.Ordinal))
                return Task.FromResult(Item(Episode("e1", "series", 1) with { UserData = new() { PlaybackPositionTicks = 20 } }));
            return Task.FromResult(LatestItems(ProgressMovie("e1", 10) with { Type = "Episode" }));
        });
        using var latest = harness.Library.ObserveLatest("a", token);
        await UntilAsync(() => latest.IsInitialized);
        harness.Messenger.Send(new PlaybackStopped("e1", "series", "season"));
        await UntilAsync(() => latest.Current[0].UserData.PlaybackPositionTicks == 20, harness.Scheduler);
    }

    [Fact]
    public async Task RecoveredStopsCoalesceResumeReadsAndSupersedeAnOlderRefresh()
    {
        var token = TestContext.Current.CancellationToken;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new ConcurrentDictionary<int, int>();
        using var harness = new LibraryHarness(async (request, cancellationToken) =>
        {
            var args = Parameters(request);
            if (!args.ContainsKey("Filters"))
                return Item(ProgressMovie(request.RequestUri!.Segments[^1], 30));
            var limit = int.Parse(args["Limit"], CultureInfo.InvariantCulture);
            var call = reads.AddOrUpdate(limit, 1, (_, count) => count + 1);
            if (call == 2 && limit == 120)
            {
                blocked.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return Items([ProgressMovie("item", 10 * call)], 1);
        });
        using var recent = harness.Library.ObserveRecent(scopeToken: token);
        using var home = harness.Library.ObserveContinueWatching(token);
        await InitializedAsync(recent);
        await UntilAsync(() => home.IsInitialized);
        harness.Messenger.Send(new PlaybackStopped("item"));
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
        harness.Messenger.Send(new PlaybackStopped("item2") { RefreshMissingParents = true });
        harness.Messenger.Send(new PlaybackStopped("item3") { RefreshMissingParents = true });
        await UntilAsync(() => recent.Items[0].UserData.PlaybackPositionTicks == 30 &&
            home.Current[0].UserData.PlaybackPositionTicks == 30, harness.Scheduler);
        harness.Scheduler.Drain();
        Assert.Null(recent.Error);
        Assert.Null(home.Error);
        Assert.Equal(3, reads[16]);
        Assert.Equal(3, reads[120]);
    }
}
