using System.Collections.Concurrent;
using System.Net;
using Mambo.Core.Contracts;
using Mambo.Core.Images;
using Mambo.Core.Persistence;
using Mambo.Core.Session;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Mambo.Core.Tests;

public sealed partial class ImagePipelineTests
{
    [Theory]
    [InlineData(1, 160)]
    [InlineData(160, 160)]
    [InlineData(161, 240)]
    [InlineData(241, 320)]
    [InlineData(641, 960)]
    [InlineData(1921, 2560)]
    [InlineData(5000, 2560)]
    public void WidthRoundingUsesRequestedPixelBuckets(int input, int expected) =>
        Assert.Equal(expected, ImageFetcher.RoundPixelWidth(input));

    [Theory]
    [InlineData(85, false)]
    [InlineData(86, true)]
    public async Task ItemIdentifierLengthUsesUtf8BytesRatherThanCharacterCount(int chineseCharacters, bool rejected)
    {
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        using var cache = new ImageByteCache(sandbox.Paths);
        using var handler = new Handler((_, _) => throw new InvalidOperationException("不应访问网络。"));
        using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        var failure = await Assert.ThrowsAsync<AppException>(() => fetcher.FetchAsync(new(new string('海', chineseCharacters), ImageKind.Primary),
            160, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(rejected ? ErrorCodes.InvalidArgument : ErrorCodes.NotLoggedIn, failure.Error.Code);
    }

    [Fact]
    public async Task ImageRouteEscapesIdentityAndUsesPlanQueryOrder()
    {
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        await using var cache = new ImageByteCache(sandbox.Paths);
        using var handler = new Handler((request, _) =>
        {
            Assert.Equal("/Items/item%20with%20space/Images/Backdrop", request.RequestUri!.AbsolutePath);
            Assert.Equal("?Tag=v%26one&MaxWidth=240&MaxHeight=0&Index=2&Quality=90", request.RequestUri.Query);
            return Task.FromResult(Bytes(1, 2, 3));
        });
        using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        await fetcher.FetchAsync(new("item with space", ImageKind.Backdrop, "v&one", 2), 161,
            cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TimelineImagesSelectAndCacheAuthenticatedFramesByTimestampSourceAndChapterIndex()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        var calls = 0;
        Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken _)
        {
            calls++;
            Assert.True(request.Headers.Contains("X-Emby-Token"));
            var route = request.RequestUri!.PathAndQuery;
            var frame = route switch
            {
                "/Items/movie/Images/Thumbnail?PositionTicks=0&MediaSourceId=a%26b&Tag=shared&MaxWidth=240&MaxHeight=0&Quality=90" => 1,
                "/Items/movie/Images/Thumbnail?PositionTicks=9000000000&MediaSourceId=a%26b&Tag=shared&MaxWidth=240&MaxHeight=0&Quality=90" => 2,
                "/Items/movie/Images/Thumbnail?PositionTicks=0&MediaSourceId=c&Tag=shared&MaxWidth=240&MaxHeight=0&Quality=90" => 3,
                "/Items/movie/Images/Chapter/7?Tag=shared&MaxWidth=240&MaxHeight=0&Quality=90" => 4,
                _ => throw new InvalidOperationException("意外的图片请求。"),
            };
            return Task.FromResult(Bytes((byte)frame));
        }
        var first = new ImageRef("movie", ImageKind.Thumbnail, "shared") { PositionTicks = 0, MediaSourceId = "a&b" };
        ImageRef[] images = [first, first with { PositionTicks = 9000000000 }, first with { MediaSourceId = "c" },
            new("movie", ImageKind.Chapter, "shared", 7)];
        for (var pass = 0; pass < 2; pass++)
        {
            await using var cache = new ImageByteCache(sandbox.Paths);
            using var wire = new Handler(Respond);
            await using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: wire);
            for (var i = 0; i < images.Length; i++)
            {
                var bytes = await fetcher.FetchAsync(images[i], 161, cancellationToken: token);
                Assert.Equal(new[] { (byte)(i + 1) }, bytes.ToArray());
            }
            await cache.WaitForPendingWritesAsync().WaitAsync(token);
            Assert.Equal(4, calls);
        }
    }

    [Theory]
    [InlineData(ImageKind.Thumbnail, HttpStatusCode.Forbidden, false)]
    [InlineData(ImageKind.Chapter, HttpStatusCode.Unauthorized, false)]
    [InlineData(ImageKind.Primary, HttpStatusCode.Unauthorized, true)]
    public async Task DeniedTimelineImageDoesNotExpirePlaybackAccount(ImageKind kind, HttpStatusCode status, bool expires)
    {
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        using var cache = new ImageByteCache(sandbox.Paths);
        using var wire = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(status)));
        await using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: wire);
        var invalidated = false;
        fetcher.AuthenticationExpired += _ => invalidated = true;
        var image = new ImageRef("movie", kind) { PositionTicks = kind == ImageKind.Thumbnail ? 0 : null };
        var error = await Assert.ThrowsAsync<AppException>(() => fetcher.FetchAsync(image, 160, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal((int)status, error.Error.Status);
        Assert.Equal(expires, invalidated);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    public async Task ThumbnailRequiresNonnegativeTimestamp(long? ticks)
    {
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        using var cache = new ImageByteCache(sandbox.Paths);
        using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid());
        var error = await Assert.ThrowsAsync<AppException>(() => fetcher.FetchAsync(
            new ImageRef("movie", ImageKind.Thumbnail) { PositionTicks = ticks }, 160, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCodes.InvalidArgument, error.Error.Code);
    }

    [Fact]
    public void EveryImageIdentityFieldChangesTheCacheKeyAndDisplayIsRedacted()
    {
        var original = Key("item-1", "v1");
        ImageRequestKey[] keys = [original, original with { AccountScope = new string('B', 64) },
            original with { ItemId = "item-2" }, original with { Type = ImageKind.Backdrop }, original with { Tag = "v2" },
            original with { MaxWidth = 240 }, original with { MaxHeight = 240 }, original with { Index = 1 }, original with { Quality = 80 }];
        Assert.Equal(keys.Length, keys.Select(key => key.Hash).Distinct(StringComparer.Ordinal).Count());
        Assert.All(keys, key => Assert.Equal(64, key.Hash.Length));
        Assert.DoesNotContain(original.AccountScope, original.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemoryCacheSeparatesUsersAndSurvivesSameUserReauthentication()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        var first = Account();
        accounts.Set(first);
        await using var cache = new ImageByteCache(sandbox.Paths);
        var calls = 0;
        using var handler = new Handler((_, _) => Task.FromResult(Bytes((byte)Interlocked.Increment(ref calls))));
        await using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        var image = new ImageRef("same-item", ImageKind.Primary);
        var original = await fetcher.FetchAsync(image, 160, cancellationToken: token);
        accounts.Set(new AccountSession(first.Secret with { UserId = Guid.NewGuid().ToString("N") }));
        var other = await fetcher.FetchAsync(image, 160, cancellationToken: token);
        accounts.Set(Account());
        var restored = await fetcher.FetchAsync(image, 160, cancellationToken: token);
        Assert.Equal(1, original.Span[0]);
        Assert.Equal(2, other.Span[0]);
        Assert.Equal(1, restored.Span[0]);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task MemoryLruRespectsAccessOrderAndEntryLimits()
    {
        using var sandbox = new Sandbox();
        using var cache = new ImageByteCache(sandbox.Paths, limits: new(8, 8, 0, 1));
        await cache.StoreAsync(Key("a"), new byte[] { 1, 2, 3, 4 }, cancellationToken: TestContext.Current.CancellationToken);
        await cache.StoreAsync(Key("b"), new byte[] { 5, 6, 7, 8 }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(await cache.TryGetAsync(Key("a"), TestContext.Current.CancellationToken));
        await cache.StoreAsync(Key("c"), new byte[] { 9, 10, 11, 12 }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(await cache.TryGetAsync(Key("b"), TestContext.Current.CancellationToken));
        Assert.NotNull(await cache.TryGetAsync(Key("a"), TestContext.Current.CancellationToken));
        Assert.Equal(8, cache.MemoryBytes);
        await cache.StoreAsync(Key("oversized"), new byte[9], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(await cache.TryGetAsync(Key("oversized"), TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(sandbox.Paths.Images, "*.img", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DiskCacheRequiresTagUpdatesAccessTimeAndRejectsCorruptVersion()
    {
        using var sandbox = new Sandbox();
        var clock = new FakeTimeProvider();
        using var cache = new ImageByteCache(sandbox.Paths, clock, new(0, 128, 1024, 1024));
        var tagged = Key("tagged", "v1");
        await cache.StoreAsync(tagged, new byte[] { 1, 2, 3 }, cancellationToken: TestContext.Current.CancellationToken);
        await cache.StoreAsync(Key("untagged"), new byte[] { 4, 5, 6 }, cancellationToken: TestContext.Current.CancellationToken);
        var path = Assert.Single(Directory.EnumerateFiles(sandbox.Paths.Images, "*.img", SearchOption.AllDirectories));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(new byte[] { 1, 2, 3 }, (await cache.TryGetAsync(tagged, TestContext.Current.CancellationToken))!.Value.ToArray());
        Assert.Equal(clock.GetUtcNow().UtcDateTime, File.GetLastWriteTimeUtc(path));
        var corrupt = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        corrupt[8] = 2;
        await File.WriteAllBytesAsync(path, corrupt, TestContext.Current.CancellationToken);
        Assert.Null(await cache.TryGetAsync(tagged, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task DiskBudgetTrimsOldestToNinetyPercentAndClearRejectsLateWrites()
    {
        using var sandbox = new Sandbox();
        var clock = new FakeTimeProvider();
        using var cache = new ImageByteCache(sandbox.Paths, clock, new(0, 128, 250, 1));
        for (var index = 0; index < 3; index++)
        {
            await cache.StoreAsync(Key("item-" + index, "v1"), new byte[100], cancellationToken: TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Null(await cache.TryGetAsync(Key("item-0", "v1"), TestContext.Current.CancellationToken));
        var files = Directory.EnumerateFiles(sandbox.Paths.Images, "*.img", SearchOption.AllDirectories).ToArray();
        Assert.True(files.Sum(path => new FileInfo(path).Length) <= 225);
        Assert.NotNull(await cache.TryGetAsync(Key("item-2", "v1"), TestContext.Current.CancellationToken));
        var generation = cache.Generation;
        await cache.ClearAsync(TestContext.Current.CancellationToken);
        await cache.StoreAsync(Key("late", "v1"), new byte[100], generation, TestContext.Current.CancellationToken);
        Assert.Empty(Directory.EnumerateFiles(sandbox.Paths.Images, "*.img", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task BlockedWriteAllowsDeliveryMemoryHitAndNextNetworkRequest()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cache = new ImageByteCache(sandbox.Paths, null, null, async (path, data, ct) =>
        {
            writing.TrySetResult();
            await release.Task.WaitAsync(ct);
            await AtomicFile.WriteAsync(path, data, cancellationToken: ct);
        });
        var calls = 0;
        using var handler = new Handler((_, _) => Task.FromResult(Bytes((byte)Interlocked.Increment(ref calls))));
        await using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler, maxConcurrent: 1);
        ImageRef cover = new("cover", ImageKind.Primary, "v1");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var first = fetcher.FetchAsync(cover, 160, cancellationToken: deadline.Token);
            await writing.Task.WaitAsync(deadline.Token);
            Assert.Equal(new byte[] { 1 }, (await first).ToArray());
            Assert.Equal(new byte[] { 1 }, (await fetcher.FetchAsync(cover, 160, cancellationToken: deadline.Token)).ToArray());
            Assert.Equal(new byte[] { 2 }, (await fetcher.FetchAsync(new("next", ImageKind.Primary), 160,
                cancellationToken: deadline.Token)).ToArray());
            Assert.Equal(2, calls);
        }
        finally { release.TrySetResult(); }
        await cache.WaitForPendingWritesAsync().WaitAsync(deadline.Token);
        using var reopened = new ImageByteCache(sandbox.Paths);
        var key = new ImageRequestKey(accounts.Current!.Scope, cover.ItemId, cover.Kind, cover.Tag, 160);
        Assert.Equal(new byte[] { 1 }, (await reopened.TryGetAsync(key, token))!.Value.ToArray());
    }

    [Theory]
    [InlineData(2, 100)]
    [InlineData(10, 8)]
    public async Task SaturationCountsActiveAndQueuedBytesAndOnlyDropsDiskCopy(int maxEntries, long maxBytes)
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cache = new ImageByteCache(sandbox.Paths, null, null, async (path, data, ct) =>
        {
            writing.TrySetResult();
            await release.Task.WaitAsync(ct);
            await AtomicFile.WriteAsync(path, data, cancellationToken: ct);
        }, maxEntries, maxBytes);
        cache.PublishDownloaded(Key("active", "v1"), new byte[4], cache.Generation, token);
        try
        {
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            foreach (var id in new[] { "queued", "overflow" })
                cache.PublishDownloaded(Key(id, "v1"), new byte[4], cache.Generation, token);
            Assert.NotNull(await cache.TryGetAsync(Key("overflow", "v1"), token));
        }
        finally { release.TrySetResult(); }
        await cache.WaitForPendingWritesAsync().WaitAsync(token);
        using var reopened = new ImageByteCache(sandbox.Paths);
        Assert.NotNull(await reopened.TryGetAsync(Key("active", "v1"), token));
        Assert.NotNull(await reopened.TryGetAsync(Key("queued", "v1"), token));
        Assert.Null(await reopened.TryGetAsync(Key("overflow", "v1"), token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearDiscardsOldWritesAndAllowsNewGenerationWithOrWithoutAccountCancellation(bool cancelAccount)
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var account = CancellationTokenSource.CreateLinkedTokenSource(token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copies = 0;
        await using var cache = new ImageByteCache(sandbox.Paths, null, null, async (path, data, ct) =>
        {
            if (Interlocked.Increment(ref copies) == 1)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            await AtomicFile.WriteAsync(path, data, cancellationToken: ct);
        });
        var previous = cache.Generation;
        cache.PublishDownloaded(Key("active", "v1"), [1], previous, account.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        cache.PublishDownloaded(Key("queued", "v1"), [2], previous, account.Token);
        if (cancelAccount) await account.CancelAsync();
        await cache.ClearAsync(token).WaitAsync(TimeSpan.FromSeconds(10), token);
        cache.PublishDownloaded(Key("late", "v1"), [3], previous, token);
        cache.PublishDownloaded(Key("new", "v1"), [4], cache.Generation, token);
        await cache.WaitForPendingWritesAsync().WaitAsync(token);
        Assert.Equal(2, copies);
        foreach (var id in new[] { "active", "queued", "late" }) Assert.Null(await cache.TryGetAsync(Key(id, "v1"), token));
        using var reopened = new ImageByteCache(sandbox.Paths);
        Assert.Equal(new byte[] { 4 }, (await reopened.TryGetAsync(Key("new", "v1"), token))!.Value.ToArray());
        Assert.Single(Directory.EnumerateFiles(sandbox.Paths.Images, "*.img", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FailedDiskWriteKeepsMemoryAndShutdownCancelsAndJoinsActiveWrite()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var cache = new ImageByteCache(sandbox.Paths, null, null, async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException();
            active.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { finished.TrySetResult(); }
        });
        cache.PublishDownloaded(Key("failed", "v1"), [1], cache.Generation, token);
        await cache.WaitForPendingWritesAsync().WaitAsync(token);
        Assert.NotNull(await cache.TryGetAsync(Key("failed", "v1"), token));
        cache.PublishDownloaded(Key("active", "v1"), [2], cache.Generation, token);
        await active.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        cache.PublishDownloaded(Key("queued", "v1"), [3], cache.Generation, token);
        await cache.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.True(finished.Task.IsCompletedSuccessfully);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task NewRequestAfterClearDoesNotJoinOrGetOverwrittenByPreviousDownload()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        await using var cache = new ImageByteCache(sandbox.Paths);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var handler = new Handler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) > 1) return Bytes(2);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Bytes(1);
        });
        await using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        ImageRef cover = new("cover", ImageKind.Primary, "v1");
        var first = fetcher.FetchAsync(cover, 160, cancellationToken: token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await cache.ClearAsync(token);
            var second = await fetcher.FetchAsync(cover, 160, cancellationToken: token).WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Equal(new byte[] { 2 }, second.ToArray());
        }
        finally { release.TrySetResult(); }
        Assert.Equal(new byte[] { 1 }, (await first).ToArray());
        Assert.Equal(new byte[] { 2 }, (await fetcher.FetchAsync(cover, 160, cancellationToken: token)).ToArray());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CallerWithCompletedDiskMissRechecksMemoryBeforeCreatingFlight()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        var account = Account();
        accounts.Set(account);
        await using var cache = new ImageByteCache(sandbox.Paths);
        using var handler = new Handler((_, _) => throw new InvalidOperationException("同一张图片重复下载。"));
        await using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        var key = new ImageRequestKey(account.Scope, "cover", ImageKind.Primary, "v1", 160);
        var generation = cache.Generation;
        Assert.Null(await cache.TryGetAsync(key, token));
        cache.PublishDownloaded(key, [1, 2, 3], generation, account.Token);
        var result = await fetcher.JoinDownloadAsync(account, key, generation, ImagePriority.Visible, token);
        Assert.Equal(new byte[] { 1, 2, 3 }, result.ToArray());
    }

    [Fact]
    public async Task UnexpectedPersistenceErrorDoesNotPreventNextFileFromBeingCommitted()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        var attempts = 0;
        await using var cache = new ImageByteCache(sandbox.Paths, null, null, (path, data, ct) =>
            Interlocked.Increment(ref attempts) == 1 ? throw new InvalidOperationException() :
                AtomicFile.WriteAsync(path, data, cancellationToken: ct));
        cache.PublishDownloaded(Key("broken", "v1"), [1], cache.Generation, token);
        await cache.WaitForPendingWritesAsync().WaitAsync(token);
        cache.PublishDownloaded(Key("valid", "v1"), [2], cache.Generation, token);
        await cache.WaitForPendingWritesAsync().WaitAsync(token);
        using var reopened = new ImageByteCache(sandbox.Paths);
        Assert.Null(await reopened.TryGetAsync(Key("broken", "v1"), token));
        Assert.Equal(new byte[] { 2 }, (await reopened.TryGetAsync(Key("valid", "v1"), token))!.Value.ToArray());
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task DuplicateWaitersShareDownloadButOneCancellationDoesNotCancelTheOther()
    {
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var handler = new Handler(async (_, token) =>
        {
            Interlocked.Increment(ref calls); started.TrySetResult();
            return await response.Task.WaitAsync(token);
        });
        using var cache = new ImageByteCache(sandbox.Paths);
        using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = fetcher.FetchAsync(new("item", ImageKind.Primary), 161, cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var second = fetcher.FetchAsync(new("item", ImageKind.Primary), 239, cancellationToken: TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        response.TrySetResult(Bytes(7, 8, 9));
        Assert.Equal(new byte[] { 7, 8, 9 }, (await second).ToArray());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task LastWaiterAndAccountCancellationStopNetworkDownloads()
    {
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        var started = new SemaphoreSlim(0);
        var canceled = new SemaphoreSlim(0);
        using var handler = new Handler(async (_, token) =>
        {
            started.Release();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { canceled.Release(); }
            return Bytes(1);
        });
        using var cache = new ImageByteCache(sandbox.Paths);
        using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = fetcher.FetchAsync(new("a", ImageKind.Primary), 160, cancellationToken: caller.Token);
        Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(await canceled.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        var second = fetcher.FetchAsync(new("b", ImageKind.Primary), 160, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        accounts.Set(null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.True(await canceled.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        started.Dispose(); canceled.Dispose();
    }

    [Fact]
    public async Task SixSlotsHonorHeroBeforeQueuedPrefetchAndPromoteDuplicateRequest()
    {
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        var calls = new ConcurrentQueue<string>();
        var started = new SemaphoreSlim(0);
        var releases = new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        using var handler = new Handler(async (request, token) =>
        {
            var item = request.RequestUri!.Segments[2].TrimEnd('/');
            calls.Enqueue(item);
            var release = releases.GetOrAdd(item, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            started.Release();
            await release.Task.WaitAsync(token);
            return Bytes(1, 2);
        });
        using var cache = new ImageByteCache(sandbox.Paths);
        using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        var active = Enumerable.Range(0, 6).Select(index => fetcher.FetchAsync(new("active-" + index, ImageKind.Primary), 160,
            ImagePriority.Prefetch, TestContext.Current.CancellationToken)).ToArray();
        for (var index = 0; index < 6; index++) Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        var low = fetcher.FetchAsync(new("low", ImageKind.Primary), 160, ImagePriority.Prefetch, TestContext.Current.CancellationToken);
        var promote = fetcher.FetchAsync(new("promote", ImageKind.Primary), 160, ImagePriority.Prefetch, TestContext.Current.CancellationToken);
        var heroDuplicate = fetcher.FetchAsync(new("promote", ImageKind.Primary), 160, ImagePriority.Hero, TestContext.Current.CancellationToken);
        Assert.Equal(6, calls.Count);
        releases["active-0"].TrySetResult();
        Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal("promote", calls.Last());
        releases["promote"].TrySetResult();
        Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal("low", calls.Last());
        foreach (var release in releases.Values) release.TrySetResult();
        await Task.WhenAll(active.Append(low).Append(promote).Append(heroDuplicate)).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(8, calls.Count);
        started.Dispose();
    }

    [Fact]
    public async Task RedirectAcrossHostNeverForwardsAuthenticationAnd404HasStableCode()
    {
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        var calls = 0;
        using var handler = new Handler((request, _) =>
        {
            calls++;
            Assert.True(request.Headers.Contains("X-Emby-Token"));
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new("https://cdn.example.invalid/image");
            return Task.FromResult(response);
        });
        using var cache = new ImageByteCache(sandbox.Paths);
        using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        var blocked = await Assert.ThrowsAsync<AppException>(() => fetcher.FetchAsync(new("item", ImageKind.Primary), 160,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(blocked.Error.Retryable);
        Assert.Equal(1, calls);
        Assert.DoesNotContain(accounts.Current!.Secret.AccessToken, blocked.Message, StringComparison.Ordinal);
        using var notFoundHandler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var notFoundFetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: notFoundHandler);
        var missing = await Assert.ThrowsAsync<AppException>(() => notFoundFetcher.FetchAsync(new("missing", ImageKind.Primary), 160,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCodes.ImageNotFound, missing.Error.Code);
        Assert.False(missing.Error.Retryable);
    }

    [Fact]
    public async Task SameOriginRedirectStripsTokenQueryAndKeepsHeaders()
    {
        using var sandbox = new Sandbox();
        using var accounts = new AccountContext();
        accounts.Set(Account());
        var calls = 0;
        using var handler = new Handler((request, _) =>
        {
            Assert.True(request.Headers.Contains("X-Emby-Token"));
            if (calls++ == 0)
            {
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new("/image?api_key=" + Guid.NewGuid().ToString("N") + "&size=160", UriKind.Relative);
                return Task.FromResult(response);
            }
            Assert.Equal("?size=160", request.RequestUri!.Query);
            return Task.FromResult(Bytes(3));
        });
        using var cache = new ImageByteCache(sandbox.Paths);
        using var fetcher = new ImageFetcher(accounts, cache, Guid.NewGuid(), handler: handler);
        Assert.Equal(new byte[] { 3 }, (await fetcher.FetchAsync(new("item", ImageKind.Primary), 160,
            cancellationToken: TestContext.Current.CancellationToken)).ToArray());
        Assert.Equal(2, calls);
    }

    private static ImageRequestKey Key(string item, string? tag = null) => new(new string('A', 64), item, ImageKind.Primary, tag, 160);
    private static AccountSession Account() => new(new SessionSecret("https://media.example.invalid", "server", "user", "演示", Guid.NewGuid().ToString("N")));
    private static HttpResponseMessage Bytes(params byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class Sandbox : IDisposable
    {
        private readonly string root = Path.Combine(FindRoot(), "artifacts", "tests", "images-" + Guid.NewGuid().ToString("N"));
        public AppPaths Paths { get; }
        public Sandbox() => Paths = new AppPaths(root);
        private static string FindRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Mambo.slnx"))) directory = directory.Parent;
            return directory?.FullName ?? AppContext.BaseDirectory;
        }
        public void Dispose()
        {
            var resolved = Path.GetFullPath(root);
            if (!resolved.StartsWith(Path.GetFullPath(Path.Combine(FindRoot(), "artifacts", "tests")) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("测试目录超出 artifacts/tests。");
            if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
        }
    }
}
