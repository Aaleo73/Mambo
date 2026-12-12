using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mambo.Core.Contracts;
using Mambo.Core.Networking;
using Mambo.Core.Persistence;
using Mambo.Core.Session;

namespace Mambo.Core.Reliability;

/// <summary>Persist delivery scope and final playback state; no token or media title.</summary>
public sealed record StopReportRecord(string ServerId, string ServerBase, string UserId, string IdempotencyId,
    string ItemId, long PlaybackStartTimeTicks, long PositionTicks)
{
    public string? MediaSourceId { get; init; }
    public string? LiveStreamId { get; init; }
    public string? PlaySessionId { get; init; }
    public string PlayMethod { get; init; } = "DirectPlay";
    public double PlaybackRate { get; init; } = 1;
    public bool CanSeek { get; init; } = true;
    public bool IsPaused { get; init; }
    public bool IsMuted { get; init; }
    public double VolumeLevel { get; init; } = 100;
    public int PlaylistIndex { get; init; }
    public int PlaylistLength { get; init; } = 1;
    public int? AudioStreamIndex { get; init; }
    public int? SubtitleStreamIndex { get; init; }
    public DateTimeOffset QueuedAt { get; init; }
    public DateTimeOffset? LastAttemptAt { get; init; }
    public int AttemptCount { get; init; }
    public string State { get; init; } = "pending";
    // 仅用于 Delivered 回调。在本地确认时确定通知归属，不受随后转码清理结束的影响。
    [JsonIgnore] internal bool ConfirmedWhileLive { get; init; }
    public override string ToString() => "StopReportRecord { <redacted> }";
}

internal sealed record StopReportDocument(int Version, ImmutableArray<StopReportRecord> Records);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StopReportDocument))]
internal sealed partial class StopOutboxJsonContext : JsonSerializerContext;

/// <summary>Durable, at-least-once stopped delivery, serialized separately from metadata traffic.</summary>
public sealed class StopOutbox : IDisposable, IAsyncDisposable
{
    private readonly string? path;
    private readonly int maxDocumentBytes;
    private readonly EmbyApi api;
    private readonly TimeProvider clock;
    private readonly Action<AppError>? deadLetterLog;
    private readonly object gate = new();
    private readonly Dictionary<(AccountSession Account, string Id), LiveReport> liveReports = [];
    private readonly Dictionary<ItemKey, ItemActivity> items = [];
    private readonly SemaphoreSlim mutations = new(1, 1);
    private readonly SemaphoreSlim flushes = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Dictionary<string, WeakReference<AccountSession>> awaitingReauthentication = new(StringComparer.Ordinal);
    private ImmutableArray<StopReportRecord> records = [];
    private ITimer? retryTimer;
    private Task? cleanupTask;
    private bool disposed;

    public StopOutbox(AppPaths paths, EmbyApi api, TimeProvider? timeProvider = null, Action<AppError>? deadLetterLog = null)
        : this(paths, api, 64 * 1024 * 1024, timeProvider, deadLetterLog) { }

    internal StopOutbox(AppPaths paths, EmbyApi api, int maxDocumentBytes, TimeProvider? timeProvider = null, Action<AppError>? deadLetterLog = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(api);
        this.api = api;
        this.maxDocumentBytes = maxDocumentBytes;
        clock = timeProvider ?? TimeProvider.System;
        this.deadLetterLog = deadLetterLog;
        try
        {
            var location = paths.Outbox;
            try { records = Read(location); }
            catch (Exception error) when (error is JsonException or AppException)
            {
                File.Move(location, location + ".corrupt-" + Guid.NewGuid().ToString("N"));
                StartupWarning = new(AppErrorKind.Persistence, ErrorCodes.PersistenceFailed,
                    "已隔离损坏的播放进度记录，部分历史进度可能未同步。", false);
            }
            // 只有读完或成功移走原件才能写入。占用解除后也不能用空队列覆盖旧文件。
            path = location;
        }
        catch (InvalidDataException)
        {
            StartupWarning = new(AppErrorKind.Persistence, ErrorCodes.PersistenceFailed,
                "当前版本不支持本地播放进度记录的格式，已保留原件并暂停保存。请更新应用。", false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StartupWarning = new(AppErrorKind.Persistence, ErrorCodes.PersistenceFailed,
                "暂时无法读取或保存播放进度记录。请检查文件占用、磁盘空间和权限后重启应用。", false);
        }
    }

    public AppError? StartupWarning { get; }
    public ImmutableArray<StopReportRecord> Snapshot { get { lock (gate) return records; } }
    /// <summary>停止已被服务器接受且本轮本地确认完成，用于恢复网络后的资料库失效。</summary>
    public event Action<AccountSession, StopReportRecord>? Delivered;

    // 一轮发送可能同时包含旧记录和几集正在上报的新记录。按账号会话和报告 ID 区分刷新来源。
    internal Task BeginLiveReport(AccountSession account, string id, string itemId)
    {
        lock (gate)
        {
            var key = new ItemKey(account, itemId);
            liveReports.Add((account, id), new(key));
            var activity = Enter(key);
            // 清除期间的新进度仍立即落盘。等 DELETE（含补偿）结束后再补 Playing 并发送。
            return activity.Clearing?.Task ?? Task.CompletedTask;
        }
    }

    internal void ReadyToSend(AccountSession account, string id)
    {
        lock (gate) liveReports[(account, id)].Ready = true;
    }

    internal bool EndLiveReport(AccountSession account, string id)
    {
        lock (gate)
        {
            if (!liveReports.Remove((account, id), out var live)) return false;
            Leave(live.Key, live.Confirmed);
            return live.Confirmed;
        }
    }

    private sealed class LiveReport(ItemKey key)
    {
        internal ItemKey Key { get; } = key;
        internal bool Ready { get; set; }
        internal bool Confirmed { get; set; }
    }

    private readonly record struct ItemKey(string ServerBase, string ServerId, string UserId, string ItemId)
    {
        internal ItemKey(AccountSession account, string itemId)
            : this(account.Address.Uri.AbsoluteUri, account.Secret.ServerId, account.Secret.UserId, itemId) { }
        public override string ToString() => "ItemKey { <redacted> }";
    }

    // gate 只保护登记和交接，不持有它等待磁盘、网络、回调或其他条目。最后一个使用者退出即回收。
    private sealed class ItemActivity
    {
        internal int Users;
        internal bool Failed;
        internal TaskCompletionSource<bool> Idle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? Clearing;
    }

    private ItemActivity Enter(ItemKey key)
    {
        if (!items.TryGetValue(key, out var activity)) items.Add(key, activity = new());
        activity.Users++;
        return activity;
    }

    private void Leave(ItemKey key, bool success)
    {
        var activity = items[key];
        activity.Failed |= !success;
        if (--activity.Users != 0) return;
        items.Remove(key);
        activity.Idle.TrySetResult(!activity.Failed);
    }

    public async Task QueueAsync(StopReportRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (path is null) throw new AppException(StartupWarning!);
        Validate(record);
        var queued = record with { ServerBase = ServerAddress.Normalize(record.ServerBase).Uri.AbsoluteUri,
            QueuedAt = clock.GetUtcNow(), AttemptCount = 0, LastAttemptAt = null, State = "pending" };
        var key = new ItemKey(queued.ServerBase, queued.ServerId, queued.UserId, queued.ItemId);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Enter(key);
        }
        var saved = false;
        try
        {
            await mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ImmutableArray<StopReportRecord> updated;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    if (IndexOf(queued.IdempotencyId) >= 0) { saved = true; return; }
                    updated = records.Add(queued);
                }
                await SaveAsync(updated, cancellationToken).ConfigureAwait(false);
                lock (gate) records = updated;
                saved = true;
            }
            finally { mutations.Release(); }
        }
        finally { lock (gate) Leave(key, saved); }
    }

    /// <summary>先确认本条目的旧停止记录，再独占该条目的网络写入直到清除完成。</summary>
    internal async Task ClearResumeAsync(AccountSession account, string itemId, Func<CancellationToken, Task> clear,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        account.Token.ThrowIfCancellationRequested();
        if (path is null) throw SyncPending();
        var key = new ItemKey(account, itemId);
        CancellationToken shutdownToken;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            shutdownToken = shutdown.Token;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, account.Token, shutdownToken);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), clock);
        using var sync = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, deadline.Token);
        TaskCompletionSource? clearing = null;
        Task? delivery = null;
        var ready = false;
        try
        {
            StopReportRecord[] pending;
            while (true)
            {
                sync.Token.ThrowIfCancellationRequested();
                Task<bool> wait;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    if (!items.TryGetValue(key, out var activity))
                    {
                        // 原子划分清除之前、之后的记录。清除期间加入的记录保留给下一轮。
                        clearing = Enter(key).Clearing = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        pending = records.Where(record => record.ItemId == itemId && Matches(record, account)).ToArray();
                        break;
                    }
                    wait = activity.Idle.Task;
                }
                if (!await wait.WaitAsync(sync.Token).ConfigureAwait(false)) throw SyncPending();
            }
            if (pending.Length != 0)
            {
                delivery = FlushPendingAsync(account, pending, forClear: true, [], sync.Token);
                await delivery.WaitAsync(sync.Token).ConfigureAwait(false);
            }
            sync.Token.ThrowIfCancellationRequested();
            ready = true;
            await clear(lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ready && !lifetime.IsCancellationRequested) { throw SyncPending(); }
        catch (AppException) when (!ready) { throw SyncPending(); }
        finally
        {
            if (clearing is not null) _ = ReleaseClearAsync(key, clearing, delivery, ready);
        }
    }

    private async Task ReleaseClearAsync(ItemKey key, TaskCompletionSource clearing, Task? delivery, bool ready)
    {
        // HTTP 或文件替换可能晚于取消返回。调用者到期立即恢复卡片，旧请求真正退出后才能交接。
        if (delivery is not null) await delivery.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (gate)
        {
            items[key].Clearing = null;
            Leave(key, ready);
        }
        clearing.TrySetResult();
    }

    private static AppException SyncPending() => new(new(AppErrorKind.Player, "playback.sync_pending",
        "播放进度还在同步，请稍后再试。", true));

    public async Task FlushAsync(AccountSession? account, TimeSpan budget, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (account is null) return;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);
        var accountToken = account.Token;
        lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
        if (!await flushes.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        var delivered = new List<StopReportRecord>();
        using var deadline = new CancellationTokenSource(budget, clock);
        using var round = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, accountToken, shutdown.Token, deadline.Token);
        try
        {
            var pending = Snapshot.Where(record => Matches(record, account)).ToArray();
            await FlushPendingAsync(account, pending, forClear: false, delivered, round.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (round.IsCancellationRequested) { }
        finally
        {
            flushes.Release();
            foreach (var record in delivered) Delivered?.Invoke(account, record);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task FlushPendingAsync(AccountSession account, StopReportRecord[] pending, bool forClear,
        List<StopReportRecord> delivered, CancellationToken cancellationToken)
    {
        var acknowledged = new HashSet<string>(StringComparer.Ordinal);
        var attempts = new List<(ItemKey Key, bool Accepted)>();
        var deferred = new HashSet<ItemKey>();
        try
        {
            foreach (var pendingRecord in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = new ItemKey(account, pendingRecord.ItemId);
                lock (gate)
                {
                    if (awaitingReauthentication.TryGetValue(pendingRecord.IdempotencyId, out var previous) &&
                        previous.TryGetTarget(out var failedAccount) && ReferenceEquals(failedAccount, account))
                    {
                        if (forClear) throw SyncPending();
                        break;
                    }
                    if (!forClear)
                    {
                        // 同项前一条尚在清除或补 Playing 时，本轮跳过该项全部后续记录，不能越序。
                        if (deferred.Contains(key)) continue;
                        if (items.TryGetValue(key, out var activity) && activity.Clearing is not null ||
                            liveReports.TryGetValue((account, pendingRecord.IdempotencyId), out var live) && !live.Ready)
                        {
                            deferred.Add(key);
                            continue;
                        }
                        Enter(key);
                        attempts.Add((key, false));
                    }
                }
                var record = await RecordAttemptAsync(pendingRecord, cancellationToken).ConfigureAwait(false);
                if (record is null)
                {
                    if (forClear) throw SyncPending();
                    deferred.Add(key);
                    attempts[^1] = (key, true);
                    continue;
                }
                try
                {
                    await api.ReportAsync(account, "Stopped", new PlaybackReport
                    {
                        ItemId = record.ItemId, MediaSourceId = record.MediaSourceId, LiveStreamId = record.LiveStreamId,
                        PlaySessionId = record.PlaySessionId, PlaybackStartTimeTicks = record.PlaybackStartTimeTicks,
                        PositionTicks = record.PositionTicks, Failed = false,
                        PlayMethod = record.PlayMethod, PlaybackRate = record.PlaybackRate,
                        CanSeek = record.CanSeek, IsPaused = record.IsPaused, IsMuted = record.IsMuted,
                        VolumeLevel = record.VolumeLevel, PlaylistIndex = record.PlaylistIndex,
                        PlaylistLength = record.PlaylistLength, AudioStreamIndex = record.AudioStreamIndex,
                        SubtitleStreamIndex = record.SubtitleStreamIndex,
                    }, cancellationToken).ConfigureAwait(false);
                    acknowledged.Add(record.IdempotencyId);
                    delivered.Add(record);
                    if (!forClear) attempts[^1] = (key, true);
                }
                catch (AppException error)
                {
                    if (error.Error.Status is 401 or 403 || error.Error.Kind == AppErrorKind.Auth)
                    {
                        await MarkAwaitingAsync(record.IdempotencyId, account, CancellationToken.None).ConfigureAwait(false);
                        if (forClear) throw;
                        break;
                    }
                    // 用户请求清零时不按死信移除任何未经确认的旧记录。
                    if (forClear) throw;
                    if (error.Error.Retryable) break;
                    acknowledged.Add(record.IdempotencyId);
                    deadLetterLog?.Invoke(error.Error);
                }
            }
        }
        finally
        {
            var committed = false;
            try
            {
                // Acknowledge only after the whole round; interruption before this write replays successes.
                if (acknowledged.Count != 0)
                    await AcknowledgeAsync(acknowledged, account, delivered, CancellationToken.None).ConfigureAwait(false);
                committed = true;
            }
            finally
            {
                if (!committed) delivered.Clear();
                lock (gate)
                    foreach (var attempt in attempts) Leave(attempt.Key, committed && attempt.Accepted);
            }
            if (forClear)
                foreach (var record in delivered) Delivered?.Invoke(account, record);
        }
    }

    /// <summary>One low-frequency timer. Session restore/login/logout additionally invoke FlushAsync directly.</summary>
    public void StartRetry(Func<AccountSession?> currentAccount)
    {
        ArgumentNullException.ThrowIfNull(currentAccount);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            retryTimer?.Dispose();
            retryTimer = clock.CreateTimer(state => { _ = RetryAsync(currentAccount); }, null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        }
    }

    private async Task RetryAsync(Func<AccountSession?> currentAccount)
    {
        try { await FlushAsync(currentAccount(), TimeSpan.FromSeconds(3), shutdown.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (shutdown.IsCancellationRequested) { }
        catch (AppException error) { deadLetterLog?.Invoke(error.Error); }
    }

    public async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
        await flushes.WaitAsync(cancellationToken).ConfigureAwait(false);
        flushes.Release();
    }

    private async Task<StopReportRecord?> RecordAttemptAsync(StopReportRecord pending, CancellationToken cancellationToken)
    {
        await mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ImmutableArray<StopReportRecord> updated;
            StopReportRecord attempted;
            lock (gate)
            {
                var index = IndexOf(pending.IdempotencyId);
                // 定向补发可能已改写或移除快照中的对象。不能凭复用的 ID 取出另一账号或新入队的记录。
                if (index < 0 || !ReferenceEquals(records[index], pending)) return null;
                attempted = records[index] with { LastAttemptAt = clock.GetUtcNow(),
                    AttemptCount = records[index].AttemptCount + 1, State = "pending" };
                updated = records.SetItem(index, attempted);
            }
            if (await SaveAsync(updated, cancellationToken, metadataOnly: true).ConfigureAwait(false))
                lock (gate) records = updated;
            return attempted;
        }
        finally { mutations.Release(); }
    }

    private async Task MarkAwaitingAsync(string id, AccountSession account, CancellationToken cancellationToken)
    {
        await mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ImmutableArray<StopReportRecord> updated;
            lock (gate)
            {
                var index = IndexOf(id);
                if (index < 0) return;
                updated = records.SetItem(index, records[index] with { State = "awaiting_reauth" });
            }
            var saved = await SaveAsync(updated, cancellationToken, metadataOnly: true).ConfigureAwait(false);
            lock (gate)
            {
                if (saved) records = updated;
                awaitingReauthentication[id] = new WeakReference<AccountSession>(account);
            }
        }
        finally { mutations.Release(); }
    }

    private async Task AcknowledgeAsync(HashSet<string> ids, AccountSession account, List<StopReportRecord> delivered,
        CancellationToken cancellationToken)
    {
        await mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ImmutableArray<StopReportRecord> updated;
            lock (gate) updated = records.Where(record => !ids.Contains(record.IdempotencyId)).ToImmutableArray();
            await SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                records = updated;
                foreach (var id in ids) awaitingReauthentication.Remove(id);
                for (var index = 0; index < delivered.Count; index++)
                {
                    var record = delivered[index];
                    if (!liveReports.TryGetValue((account, record.IdempotencyId), out var live)) continue;
                    live.Confirmed = true;
                    delivered[index] = record with { ConfirmedWhileLive = true };
                }
            }
        }
        finally { mutations.Release(); }
    }

    private int IndexOf(string id)
    {
        for (var index = 0; index < records.Length; index++) if (records[index].IdempotencyId == id) return index;
        return -1;
    }

    private async Task<bool> SaveAsync(ImmutableArray<StopReportRecord> values, CancellationToken cancellationToken, bool metadataOnly = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new StopReportDocument(1, values), StopOutboxJsonContext.Default.StopReportDocument);
        if (bytes.Length > maxDocumentBytes)
        {
            // 满队列仍应重放。仅重试时间和状态放不下时保留原记录，不能因此阻塞发送。
            if (metadataOnly) return false;
            throw new AppException(new(AppErrorKind.Persistence, ErrorCodes.PersistenceFailed,
                "播放进度记录已满，请联网同步后重试。", true));
        }
        await AtomicFile.WriteAsync(path!, bytes, cancellationToken: cancellationToken).ConfigureAwait(false);
        return true;
    }

    private ImmutableArray<StopReportRecord> Read(string path)
    {
        var bytes = AtomicFile.Read(path, maxDocumentBytes);
        if (bytes is null) return [];
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number)) throw new JsonException();
        // 新版本的记录结构也可能已经改变，先检查版本再解释内容。
        if (number != 1) throw new InvalidDataException();
        var document = root.Deserialize(StopOutboxJsonContext.Default.StopReportDocument);
        if (document is null || document.Records.IsDefault) throw new JsonException();
        foreach (var record in document.Records)
        {
            if (record is null) throw new JsonException();
            Validate(record);
        }
        return document.Records.DistinctBy(record => record.IdempotencyId, StringComparer.Ordinal).ToImmutableArray();
    }

    private static bool Matches(StopReportRecord record, AccountSession account) =>
        record.ServerId == account.Secret.ServerId && record.UserId == account.Secret.UserId &&
        record.ServerBase == account.Address.Uri.AbsoluteUri;

    private static void Validate(StopReportRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.ServerId) || string.IsNullOrWhiteSpace(record.UserId) ||
            string.IsNullOrWhiteSpace(record.ItemId) || !Guid.TryParse(record.IdempotencyId, out _) ||
            record.PlaybackStartTimeTicks < 0 || record.PositionTicks < 0 || record.AttemptCount < 0 ||
            record.PlayMethod is not ("DirectPlay" or "DirectStream" or "Transcode") ||
            !double.IsFinite(record.PlaybackRate) || record.PlaybackRate <= 0 ||
            !double.IsFinite(record.VolumeLevel) || record.VolumeLevel is < 0 or > 100 ||
            record.PlaylistIndex < 0 || record.PlaylistLength < 1 || record.PlaylistIndex >= record.PlaylistLength ||
            record.State is not ("pending" or "awaiting_reauth"))
            throw new AppException(new(AppErrorKind.Contract, ErrorCodes.InvalidArgument, "停止记录字段无效。", false));
        _ = ServerAddress.Normalize(record.ServerBase);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            retryTimer?.Dispose();
            shutdown.Cancel();
            cleanupTask = CleanupAsync();
        }
    }

    private async Task CleanupAsync()
    {
        Task[] clearings;
        lock (gate) clearings = items.Values.Where(item => item.Clearing is not null).Select(item => item.Clearing!.Task).ToArray();
        await Task.WhenAll(clearings).ConfigureAwait(false);
        await flushes.WaitAsync().ConfigureAwait(false);
        await mutations.WaitAsync().ConfigureAwait(false);
        mutations.Release();
        flushes.Release();
        mutations.Dispose();
        flushes.Dispose();
        shutdown.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        Task cleanup;
        lock (gate) cleanup = cleanupTask!;
        await cleanup.ConfigureAwait(false);
    }
}
