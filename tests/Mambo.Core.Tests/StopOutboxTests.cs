using System.Net;
using System.Text.Json;
using Mambo.Core.Contracts;
using Mambo.Core.Networking;
using Mambo.Core.Persistence;
using Mambo.Core.Reliability;
using Mambo.Core.Session;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Mambo.Core.Tests;

public sealed class StopOutboxTests
{
    [Fact]
    public async Task QueuePersistsBeforeReturningDeduplicatesAndNeverStoresCredentials()
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        using var api = Api((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var outbox = new StopOutbox(sandbox.Paths, api);
        var record = Record(account);
        await outbox.QueueAsync(record, TestContext.Current.CancellationToken);
        await outbox.QueueAsync(record with { PositionTicks = 200 }, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(sandbox.Paths.Outbox, TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(1, document.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(1, document.RootElement.GetProperty("records").GetArrayLength());
        Assert.DoesNotContain(account.Secret.AccessToken, json, StringComparison.Ordinal);
        Assert.DoesNotContain("accessToken", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(document.RootElement.GetProperty("records").EnumerateArray().SelectMany(row => row.EnumerateObject()),
            property => property.Name.Equals("title", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Equals("mediaTitle", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("example.invalid", record.ToString(), StringComparison.Ordinal);
        using var restored = new StopOutbox(sandbox.Paths, api);
        Assert.Equal(record.IdempotencyId, Assert.Single(restored.Snapshot).IdempotencyId);
        Assert.Equal(record.PositionTicks, restored.Snapshot[0].PositionTicks);
    }

    [Fact]
    public async Task OfflineStopRetainsActualPlaybackStateAcrossReloadAndAuthenticatedReplay()
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        var record = Record(account) with
        {
            PositionTicks = 987654321, MediaSourceId = Guid.NewGuid().ToString("N"),
            PlaySessionId = Guid.NewGuid().ToString("N"), LiveStreamId = Guid.NewGuid().ToString("N"),
            PlaybackRate = 1.75, PlayMethod = "Transcode", CanSeek = false, IsPaused = true, IsMuted = true,
            VolumeLevel = 36, PlaylistIndex = 2, PlaylistLength = 5, AudioStreamIndex = 7, SubtitleStreamIndex = 11,
        };
        using (var offlineApi = Api((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))))
        {
            await using var offline = new StopOutbox(sandbox.Paths, offlineApi);
            await offline.QueueAsync(record, TestContext.Current.CancellationToken);
            await offline.FlushAsync(account, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(1, Assert.Single(offline.Snapshot).AttemptCount);
        }
        using var authenticated = new AccountSession(account.Secret with { AccessToken = Guid.NewGuid().ToString("N") });
        var bodies = new List<JsonElement>();
        using var onlineApi = Api(async (request, token) =>
        {
            Assert.Equal(authenticated.Secret.AccessToken, Assert.Single(request.Headers.GetValues("X-Emby-Token")));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            bodies.Add(body.RootElement.Clone());
            return new(HttpStatusCode.OK);
        });
        await using var restored = new StopOutbox(sandbox.Paths, onlineApi);
        var saved = Assert.Single(restored.Snapshot);
        Assert.Equal(record.IdempotencyId, saved.IdempotencyId);
        Assert.Equal(record.PlaybackRate, saved.PlaybackRate);
        Assert.Equal(record.PlayMethod, saved.PlayMethod);
        await restored.FlushAsync(authenticated, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var wire = Assert.Single(bodies);
        Assert.Equal(record.ItemId, wire.GetProperty("ItemId").GetString());
        Assert.Equal(record.MediaSourceId, wire.GetProperty("MediaSourceId").GetString());
        Assert.Equal(record.PlaySessionId, wire.GetProperty("PlaySessionId").GetString());
        Assert.Equal(record.LiveStreamId, wire.GetProperty("LiveStreamId").GetString());
        Assert.Equal(record.PlaybackStartTimeTicks, wire.GetProperty("PlaybackStartTimeTicks").GetInt64());
        Assert.Equal(record.PositionTicks, wire.GetProperty("PositionTicks").GetInt64());
        Assert.Equal(record.PlaybackRate, wire.GetProperty("PlaybackRate").GetDouble());
        Assert.Equal(record.PlayMethod, wire.GetProperty("PlayMethod").GetString());
        Assert.Equal(record.CanSeek, wire.GetProperty("CanSeek").GetBoolean());
        Assert.Equal(record.IsPaused, wire.GetProperty("IsPaused").GetBoolean());
        Assert.Equal(record.IsMuted, wire.GetProperty("IsMuted").GetBoolean());
        Assert.Equal(record.VolumeLevel, wire.GetProperty("VolumeLevel").GetDouble());
        Assert.Equal(record.PlaylistIndex, wire.GetProperty("PlaylistIndex").GetInt32());
        Assert.Equal(record.PlaylistLength, wire.GetProperty("PlaylistLength").GetInt32());
        Assert.Equal(record.AudioStreamIndex, wire.GetProperty("AudioStreamIndex").GetInt32());
        Assert.Equal(record.SubtitleStreamIndex, wire.GetProperty("SubtitleStreamIndex").GetInt32());
        Assert.False(wire.GetProperty("Failed").GetBoolean());
        Assert.Empty(restored.Snapshot);
        var finalJson = await File.ReadAllTextAsync(sandbox.Paths.Outbox, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(account.Secret.AccessToken, finalJson, StringComparison.Ordinal);
        Assert.DoesNotContain(authenticated.Secret.AccessToken, finalJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"version":1,"records":[null]}""")]
    [InlineData("""{"version":1,"records":[{}]}""")]
    public async Task CorruptionIsQuarantinedAndNewStopsSurviveRestart(string corrupt)
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        using var api = Api((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var token = TestContext.Current.CancellationToken;
        var path = sandbox.Paths.Outbox;
        await File.WriteAllTextAsync(path, corrupt, token);
        var record = Record(account);
        using (var outbox = new StopOutbox(sandbox.Paths, api))
        {
            Assert.NotNull(outbox.StartupWarning);
            Assert.Equal(AppErrorKind.Persistence, outbox.StartupWarning.Kind);
            Assert.DoesNotContain(sandbox.Paths.Root, outbox.StartupWarning.Message, StringComparison.Ordinal);
            Assert.Empty(outbox.Snapshot);
            await outbox.QueueAsync(record, token);
        }
        var backup = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.corrupt-*"));
        Assert.Equal(corrupt, await File.ReadAllTextAsync(backup, token));
        using var restored = new StopOutbox(sandbox.Paths, api);
        Assert.Null(restored.StartupWarning);
        Assert.Equal(record.IdempotencyId, Assert.Single(restored.Snapshot).IdempotencyId);
    }

    [Fact]
    public async Task NewerDocumentFormatIsPreservedEvenWhenRecordsHaveChangedShape()
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        using var api = Api((_, _) => throw new InvalidOperationException());
        var token = TestContext.Current.CancellationToken;
        const string document = """{"version":2,"records":{}}""";
        await File.WriteAllTextAsync(sandbox.Paths.Outbox, document, token);
        using var outbox = new StopOutbox(sandbox.Paths, api);
        var failure = await Assert.ThrowsAsync<AppException>(() => outbox.QueueAsync(Record(account), token));
        Assert.Equal(outbox.StartupWarning, failure.Error);
        Assert.Equal(document, await File.ReadAllTextAsync(sandbox.Paths.Outbox, token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task InvalidStopSpeedIsRejectedBeforePersistence(double speed)
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        using var api = Api((_, _) => throw new InvalidOperationException());
        using var outbox = new StopOutbox(sandbox.Paths, api);
        var failure = await Assert.ThrowsAsync<AppException>(() => outbox.QueueAsync(
            Record(account) with { PlaybackRate = speed }, TestContext.Current.CancellationToken));
        Assert.Equal(AppErrorKind.Contract, failure.Error.Kind);
        Assert.False(File.Exists(sandbox.Paths.Outbox));
    }

    [Theory]
    [InlineData(FileShare.None)]
    [InlineData(FileShare.Read)]
    public async Task UnreadableOrUnmovableFileIsNeverReplacedAfterUnlock(FileShare share)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "文件共享删除权限验证需要 Windows。");
        using var sandbox = new Sandbox();
        using var account = Account();
        using var api = Api((_, _) => throw new InvalidOperationException());
        var token = TestContext.Current.CancellationToken;
        var path = sandbox.Paths.Outbox;
        if (share == FileShare.None)
        {
            using var initial = new StopOutbox(sandbox.Paths, api);
            await initial.QueueAsync(Record(account), token);
        }
        else await File.WriteAllTextAsync(path, "{", token);
        var original = await File.ReadAllBytesAsync(path, token);
        StopOutbox OpenWhileLocked()
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, share);
            return new StopOutbox(sandbox.Paths, api);
        }
        using var outbox = OpenWhileLocked();
        var failure = await Assert.ThrowsAsync<AppException>(() => outbox.QueueAsync(Record(account), token));
        Assert.Equal(outbox.StartupWarning, failure.Error);
        Assert.Equal(AppErrorKind.Persistence, failure.Error.Kind);
        Assert.DoesNotContain(sandbox.Paths.Root, failure.Message, StringComparison.Ordinal);
        var blocked = await Assert.ThrowsAsync<AppException>(() => outbox.ClearResumeAsync(account, "item",
            _ => throw new InvalidOperationException("原队列未读出，不能清除。"), token));
        Assert.True(blocked.Error.Retryable);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
    }

    [Fact]
    public async Task AtomicQueuePublicationLeavesOpenReaderOnItsOriginalSnapshot()
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        using var api = Api((_, _) => throw new InvalidOperationException("入队不应发送网络请求。"));
        using var outbox = new StopOutbox(sandbox.Paths, api);
        await outbox.QueueAsync(Record(account), TestContext.Current.CancellationToken);
        await using var oldReader = new FileStream(sandbox.Paths.Outbox, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        try { await outbox.QueueAsync(Record(account) with { ItemId = "second-item" }, TestContext.Current.CancellationToken); }
        catch (AppException failure) { Assert.Fail($"停止记录原子替换失败，安全 HRESULT：{failure.Error.DiagnosticId}"); }
        using var original = await JsonDocument.ParseAsync(oldReader, cancellationToken: TestContext.Current.CancellationToken);
        using var current = JsonDocument.Parse(await File.ReadAllTextAsync(sandbox.Paths.Outbox, TestContext.Current.CancellationToken));
        Assert.Equal(1, original.RootElement.GetProperty("records").GetArrayLength());
        Assert.Equal(2, current.RootElement.GetProperty("records").GetArrayLength());
        Assert.Equal(2, outbox.Snapshot.Length);
    }

    [Fact]
    public async Task FlushOnlySendsExactScopeAndPersistsAttemptBeforeHttp()
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        var sent = new List<string>();
        using var api = Api(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var item = body.RootElement.GetProperty("ItemId").GetString()!;
            sent.Add(item);
            Assert.False(body.RootElement.GetProperty("Failed").GetBoolean());
            Assert.True(request.Headers.Contains("X-Emby-Token"));
            using var persisted = JsonDocument.Parse(await File.ReadAllTextAsync(sandbox.Paths.Outbox, token));
            var row = persisted.RootElement.GetProperty("records").EnumerateArray().Single(record => record.GetProperty("itemId").GetString() == item);
            Assert.Equal(1, row.GetProperty("attemptCount").GetInt32());
            Assert.Equal(JsonValueKind.String, row.GetProperty("lastAttemptAt").ValueKind);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var outbox = new StopOutbox(sandbox.Paths, api);
        var matching = Record(account) with { ItemId = "matching" };
        await outbox.QueueAsync(Record(account) with { ServerId = "other-server", ItemId = "wrong-server" }, TestContext.Current.CancellationToken);
        await outbox.QueueAsync(Record(account) with { UserId = "other-user", ItemId = "wrong-user" }, TestContext.Current.CancellationToken);
        await outbox.QueueAsync(Record(account) with { ServerBase = "https://other.example.invalid", ItemId = "wrong-address" }, TestContext.Current.CancellationToken);
        await outbox.QueueAsync(matching, TestContext.Current.CancellationToken);
        await outbox.FlushAsync(null, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Empty(sent);
        await outbox.FlushAsync(account, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Collection(sent, item => Assert.Equal("matching", item));
        Assert.Equal(3, outbox.Snapshot.Length);
        Assert.All(outbox.Snapshot, record => Assert.Equal(0, record.AttemptCount));
    }

    [Fact]
    public async Task RoundAcknowledgesSuccessOnlyAtEndAndRetryableFailureStopsLaterRecords()
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        var calls = 0;
        using var api = Api(async (_, token) =>
        {
            calls++;
            using var persisted = JsonDocument.Parse(await File.ReadAllTextAsync(sandbox.Paths.Outbox, token));
            // Even the successful first report is recoverable while the second request is in flight.
            Assert.Equal(3, persisted.RootElement.GetProperty("records").GetArrayLength());
            return new HttpResponseMessage(calls == 1 ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
        });
        using var outbox = new StopOutbox(sandbox.Paths, api);
        var first = Record(account);
        var second = Record(account);
        var third = Record(account);
        foreach (var record in new[] { first, second, third }) await outbox.QueueAsync(record, TestContext.Current.CancellationToken);
        await outbox.FlushAsync(account, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
        Assert.Equal(new[] { second.IdempotencyId, third.IdempotencyId }, outbox.Snapshot.Select(record => record.IdempotencyId));
        Assert.Equal(1, outbox.Snapshot[0].AttemptCount);
        Assert.Equal(0, outbox.Snapshot[1].AttemptCount);
        using var restored = new StopOutbox(sandbox.Paths, api);
        Assert.Equal(2, restored.Snapshot.Length);
    }

    [Theory]
    [InlineData(401, true, "awaiting_reauth")]
    [InlineData(403, true, "awaiting_reauth")]
    [InlineData(408, true, "pending")]
    [InlineData(425, true, "pending")]
    [InlineData(429, true, "pending")]
    [InlineData(500, true, "pending")]
    [InlineData(400, false, null)]
    [InlineData(404, false, null)]
    public async Task FailureClassificationKeepsRetryableReportsAndDropsDeadLetters(int status, bool retained, string? state)
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        using var api = Api((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        var dead = new List<AppError>();
        using var outbox = new StopOutbox(sandbox.Paths, api, deadLetterLog: dead.Add);
        await outbox.QueueAsync(Record(account), TestContext.Current.CancellationToken);
        await outbox.FlushAsync(account, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(retained ? 1 : 0, outbox.Snapshot.Length);
        if (retained) Assert.Equal(state, outbox.Snapshot[0].State);
        Assert.Equal(retained ? 0 : 1, dead.Count);
    }

    [Fact]
    public async Task FullOutboxRejectsNewReportsButCanReauthenticateAndDrain()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var account = Account();
        var calls = 0;
        using var api = Api((_, _) => Task.FromResult(new HttpResponseMessage(++calls == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)));
        var record = Record(account);
        using (var first = new StopOutbox(sandbox.Paths, api)) await first.QueueAsync(record, token);
        var original = await File.ReadAllBytesAsync(sandbox.Paths.Outbox, token);
        using (var full = new StopOutbox(sandbox.Paths, api, original.Length))
        {
            await full.QueueAsync(record, token);
            var error = await Assert.ThrowsAsync<AppException>(() => full.QueueAsync(Record(account), token));
            Assert.Equal(AppErrorKind.Persistence, error.Error.Kind);
            Assert.Equal(record.IdempotencyId, Assert.Single(full.Snapshot).IdempotencyId);
            Assert.Equal(original, await File.ReadAllBytesAsync(sandbox.Paths.Outbox, token));
            await full.FlushAsync(account, TimeSpan.FromSeconds(3), token);
            await full.FlushAsync(account, TimeSpan.FromSeconds(3), token);
            Assert.Equal(1, calls);
            Assert.True(new FileInfo(sandbox.Paths.Outbox).Length <= original.Length);
        }
        using var authenticated = Account();
        using (var restored = new StopOutbox(sandbox.Paths, api, original.Length))
        {
            Assert.Equal(record.PositionTicks, Assert.Single(restored.Snapshot).PositionTicks);
            await restored.FlushAsync(authenticated, TimeSpan.FromSeconds(3), token);
            Assert.Equal(2, calls);
        }
        using var reopened = new StopOutbox(sandbox.Paths, api);
        Assert.Null(reopened.StartupWarning);
        Assert.Empty(reopened.Snapshot);
    }

    [Fact]
    public async Task AuthenticationFailureWaitsForNewSessionThenReplaysPendingReport()
    {
        using var sandbox = new Sandbox();
        using var oldAccount = Account();
        var calls = 0;
        using var api = Api((_, _) => Task.FromResult(new HttpResponseMessage(++calls == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)));
        using var outbox = new StopOutbox(sandbox.Paths, api);
        await outbox.QueueAsync(Record(oldAccount), TestContext.Current.CancellationToken);
        await outbox.FlushAsync(oldAccount, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await outbox.FlushAsync(oldAccount, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
        Assert.Equal("awaiting_reauth", outbox.Snapshot[0].State);
        using var authenticated = new AccountSession(oldAccount.Secret with { AccessToken = Guid.NewGuid().ToString("N") });
        await outbox.FlushAsync(authenticated, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
        Assert.Empty(outbox.Snapshot);
    }

    [Fact]
    public async Task ConcurrentFlushIsIgnoredAndBudgetCancelsNetworkWithRecordRetained()
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        var clock = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var api = Api(async (_, token) =>
        {
            Interlocked.Increment(ref calls); started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        await using var outbox = new StopOutbox(sandbox.Paths, api, clock);
        await outbox.QueueAsync(Record(account), TestContext.Current.CancellationToken);
        var active = outbox.FlushAsync(account, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await outbox.FlushAsync(account, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromSeconds(3));
        await active;
        Assert.Equal(1, Assert.Single(outbox.Snapshot).AttemptCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task ClearRejectsUnconfirmedStopAndPreservesItForRecovery(HttpStatusCode failure)
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var account = Account();
        var calls = 0;
        var cleared = false;
        var record = Record(account);
        using var api = Api((_, _) => Task.FromResult(new HttpResponseMessage(++calls == 1 ? failure : HttpStatusCode.OK)));
        using (var outbox = new StopOutbox(sandbox.Paths, api))
        {
            await outbox.QueueAsync(record, token);
            Task ClearAsync() => outbox.ClearResumeAsync(account, record.ItemId, _ =>
            {
                cleared = true;
                return Task.CompletedTask;
            }, token);
            var error = await Assert.ThrowsAsync<AppException>(ClearAsync);
            Assert.True(error.Error.Retryable);
            Assert.Equal("播放进度还在同步，请稍后再试。", error.Message);
            if (failure == HttpStatusCode.Unauthorized) await Assert.ThrowsAsync<AppException>(ClearAsync);
            Assert.Equal(1, calls);
            Assert.False(cleared);
        }
        using var restored = new StopOutbox(sandbox.Paths, api);
        using var renewed = new AccountSession(account.Secret with { AccessToken = Guid.NewGuid().ToString("N") });
        Assert.Equal(record.IdempotencyId, Assert.Single(restored.Snapshot).IdempotencyId);
        await restored.ClearResumeAsync(renewed, record.ItemId, _ =>
        {
            using var persisted = new StopOutbox(sandbox.Paths, api);
            Assert.Empty(persisted.Snapshot);
            cleared = true;
            return Task.CompletedTask;
        }, token);
        Assert.True(cleared);
        using var final = new StopOutbox(sandbox.Paths, api);
        await final.FlushAsync(renewed, TimeSpan.FromSeconds(3), token);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ClearWaitsForQueueWriteAndRequiresDurableAcknowledgement()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "文件替换的共享权限验证需要 Windows。");
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var account = Account();
        FileStream? locked = null;
        using var api = Api((_, _) =>
        {
            locked = File.Open(sandbox.Paths.Outbox, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var outbox = new StopOutbox(sandbox.Paths, api);
        await outbox.QueueAsync(Record(account) with { ItemId = "other" }, token);
        var record = Record(account);
        try
        {
            Task enqueue;
            Task clear;
            using (File.Open(sandbox.Paths.Outbox, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                enqueue = outbox.QueueAsync(record, token);
                clear = outbox.ClearResumeAsync(account, record.ItemId,
                    _ => throw new InvalidOperationException("旧记录尚未从磁盘移除。"), token);
                Assert.False(clear.IsCompleted);
            }
            await enqueue;
            var error = await Assert.ThrowsAsync<AppException>(() => clear);
            Assert.True(error.Error.Retryable);
            Assert.NotNull(locked);
            Assert.Equal(2, outbox.Snapshot.Length);
        }
        finally { locked?.Dispose(); }
        using var restored = new StopOutbox(sandbox.Paths, api);
        Assert.Contains(restored.Snapshot, item => item.IdempotencyId == record.IdempotencyId);
    }

    [Fact]
    public async Task InFlightTimeoutAndCallerCancellationNeverCancelExistingStopOrClearIt()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var account = Account();
        var clock = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var api = Api(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new(HttpStatusCode.OK);
        });
        await using var outbox = new StopOutbox(sandbox.Paths, api, clock);
        var record = Record(account);
        await outbox.QueueAsync(record, token);
        var flush = outbox.FlushAsync(account, TimeSpan.FromSeconds(30), token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        Task ClearAsync(CancellationToken ct) => outbox.ClearResumeAsync(account, record.ItemId,
            _ => throw new InvalidOperationException("未确认停止不能清除。"), ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled = ClearAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        var timeout = ClearAsync(token);
        clock.Advance(TimeSpan.FromSeconds(3));
        var error = await Assert.ThrowsAsync<AppException>(() => timeout.WaitAsync(TimeSpan.FromSeconds(10), token));
        Assert.True(error.Error.Retryable);
        Assert.False(flush.IsCompleted);
        Assert.Single(outbox.Snapshot);
        release.TrySetResult();
        await flush;
        Assert.Equal(1, calls);
        Assert.Empty(outbox.Snapshot);
    }

    [Fact]
    public async Task LateStopAfterClearDeadlineCannotTriggerDeleteOrRaceAnotherReplay()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var account = Account();
        var clock = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var clears = 0;
        using var api = Api(async (_, _) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            // 模拟传输层未及时响应撤销。
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            return new(HttpStatusCode.ServiceUnavailable);
        });
        await using (var outbox = new StopOutbox(sandbox.Paths, api, clock))
        {
            await outbox.QueueAsync(Record(account), token);
            var clear = outbox.ClearResumeAsync(account, "item", _ =>
            {
                Interlocked.Increment(ref clears);
                return Task.CompletedTask;
            }, token);
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                clock.Advance(TimeSpan.FromSeconds(3));
                var failure = await Assert.ThrowsAsync<AppException>(() => clear.WaitAsync(TimeSpan.FromSeconds(5), token));
                Assert.True(failure.Error.Retryable);
                await outbox.FlushAsync(account, TimeSpan.FromSeconds(3), token);
                Assert.Equal(1, calls);
            }
            finally { release.TrySetResult(); }
        }
        using var restored = new StopOutbox(sandbox.Paths, api);
        Assert.Single(restored.Snapshot);
        Assert.Equal(0, clears);
    }

    [Fact]
    public async Task StaleFlushSnapshotCannotSendReusedReportIdFromAnotherAccount()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var account = Account();
        using var second = new AccountSession(account.Secret with { UserId = "other" });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var api = Api(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return new(HttpStatusCode.OK);
        });
        await using var outbox = new StopOutbox(sandbox.Paths, api);
        var original = Record(account);
        await outbox.QueueAsync(Record(account) with { ItemId = "unrelated" }, token);
        await outbox.QueueAsync(original, token);
        var flush = outbox.FlushAsync(account, TimeSpan.FromSeconds(30), token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        await outbox.ClearResumeAsync(account, original.ItemId, _ => Task.CompletedTask, token);
        await outbox.QueueAsync(Record(second) with { IdempotencyId = original.IdempotencyId }, token);
        release.TrySetResult();
        await flush;
        Assert.Equal(2, calls);
        Assert.Equal(second.Secret.UserId, Assert.Single(outbox.Snapshot).UserId);
    }

    [Fact]
    public async Task ClearCanBypassUnrelatedBlockedStopAndDoesNotConsumeNewerProgress()
    {
        var token = TestContext.Current.CancellationToken;
        using var sandbox = new Sandbox();
        using var account = Account();
        using var second = new AccountSession(account.Secret with { UserId = "other" });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new System.Collections.Concurrent.ConcurrentQueue<long>();
        using var api = Api(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            var position = body.RootElement.GetProperty("PositionTicks").GetInt64();
            calls.Enqueue(position);
            if (position == 10)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return new(HttpStatusCode.OK);
        });
        await using var outbox = new StopOutbox(sandbox.Paths, api);
        await outbox.QueueAsync(Record(account) with { ItemId = "unrelated", PositionTicks = 10 }, token);
        await outbox.QueueAsync(Record(account) with { PositionTicks = 20 }, token);
        await outbox.QueueAsync(Record(second) with { PositionTicks = 30 }, token);
        var flush = outbox.FlushAsync(account, TimeSpan.FromSeconds(30), token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        var failure = new InvalidOperationException("模拟清除请求失败。");
        var clear = outbox.ClearResumeAsync(account, "item", async ct =>
        {
            Assert.Equal([10L, 20L], calls);
            Assert.False(flush.IsCompleted);
            await outbox.QueueAsync(Record(account) with { PositionTicks = 40 }, ct);
            release.TrySetResult();
            await flush.WaitAsync(ct);
            await outbox.FlushAsync(account, TimeSpan.FromSeconds(3), ct);
            Assert.Equal([10L, 20L], calls);
            throw failure;
        }, token);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => clear.WaitAsync(TimeSpan.FromSeconds(10), token)));
        await outbox.FlushAsync(account, TimeSpan.FromSeconds(3), token);
        Assert.Equal([10L, 20L, 40L], calls);
        Assert.Equal(30, Assert.Single(outbox.Snapshot).PositionTicks);
    }

    [Fact]
    public async Task RetryTimerSelectsCurrentAccountOnlyAtFiveMinuteIntervals()
    {
        using var sandbox = new Sandbox();
        using var account = Account();
        var clock = new FakeTimeProvider();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var api = Api((_, _) =>
        {
            Interlocked.Increment(ref calls); sent.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        await using var outbox = new StopOutbox(sandbox.Paths, api, clock);
        await outbox.QueueAsync(Record(account), TestContext.Current.CancellationToken);
        outbox.StartRetry(() => account);
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(0, calls);
        clock.Advance(TimeSpan.FromMinutes(1));
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        // Timer delivery can still be completing its final disk acknowledgment when HTTP returns.
        await outbox.WaitForIdleAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
    }

    private static AccountSession Account() => new(new SessionSecret("https://media.example.invalid", "server", "user", "演示", Guid.NewGuid().ToString("N")));
    private static StopReportRecord Record(AccountSession account) => new(account.Secret.ServerId, account.Address.Uri.AbsoluteUri,
        account.Secret.UserId, Guid.NewGuid().ToString("N"), "item", 100, 1000);
    private static EmbyApi Api(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => new(Guid.NewGuid(), new Handler(send));
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class Sandbox : IDisposable
    {
        private readonly string root = Path.Combine(FindRoot(), "artifacts", "tests", "outbox-" + Guid.NewGuid().ToString("N"));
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
