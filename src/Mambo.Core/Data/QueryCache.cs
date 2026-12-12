using System.Collections.Immutable;
using Mambo.Core.Contracts;
using Mambo.Core.Session;

namespace Mambo.Core.Data;

public sealed record QueryKey(string Scope, string Kind, string Args = "")
{
    public string LocalKey => Kind + "|" + Args;
    public bool Persist => Kind is "libraries" or "hero" or "continue" or "latest" or "library-first";
}

/// <summary>账号隔离的共享 SWR；最后一个观察释放后取消请求，写入与删除按作用域串行。</summary>
public sealed class QueryCache(IUiScheduler scheduler, QueryPersistence persistence, TimeProvider? timeProvider = null,
    Func<string, Dictionary<string, QuerySnapshot>, CancellationToken, Task>? write = null) : IDisposable, IAsyncDisposable
{
    private const int MaxIdleEntries = 64;
    private readonly object gate = new();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Func<string, Dictionary<string, QuerySnapshot>, CancellationToken, Task> writer = write ?? persistence.SaveAsync;
    private readonly Dictionary<QueryKey, IEntry> entries = new();
    private readonly LinkedList<QueryKey> idleEntries = new();
    private readonly Dictionary<string, ScopeState> scopes = new(StringComparer.Ordinal);
    private readonly HashSet<Task> writes = [];
    private bool disposed;
    private Task? disposal;

    /// <summary>当前可见首页卡片中仍来自磁盘快照的对象数；仅按引用去重，不公开身份或内容。</summary>
    public int CountRestoredHomeItems(IEnumerable<MediaItem> visibleItems)
    {
        ArgumentNullException.ThrowIfNull(visibleItems);
        var visible = new HashSet<MediaItem>(visibleItems, ReferenceEqualityComparer.Instance);
        lock (gate)
        {
            if (disposed || visible.Count == 0) return 0;
            var restored = new HashSet<MediaItem>(ReferenceEqualityComparer.Instance);
            foreach (var pair in entries)
            {
                if (pair.Key.Kind is not ("continue" or "latest")) continue;
                foreach (var item in pair.Value.PersistedHomeItems)
                    if (visible.Contains(item)) restored.Add(item);
            }
            return restored.Count;
        }
    }

    public IQuery<T> Observe<T>(QueryKey key, AccountSession account, Func<CancellationToken, Task<T>> fetch,
        TimeSpan? staleAfter = null, bool updateFetcher = true, CancellationToken scopeToken = default)
        => Subscribe(key, account, fetch, staleAfter, updateFetcher, autoRefresh: true, scopeToken, out _);

    private Entry<T>.Observation Subscribe<T>(QueryKey key, AccountSession account, Func<CancellationToken, Task<T>> fetch,
        TimeSpan? staleAfter, bool updateFetcher, bool autoRefresh, CancellationToken scopeToken, out bool refresh)
    {
        Entry<T>.Observation observation;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            account.Token.ThrowIfCancellationRequested();
            var scope = GetScope(key.Scope);
            if (scope.Clearing || ReferenceEquals(scope.ClearedAccount, account)) throw new OperationCanceledException(account.Token);
            scope.Account = account;
            Entry<T> entry;
            if (!entries.TryGetValue(key, out var found) || !ReferenceEquals(found.Account, account))
            {
                found?.Dispose();
                entry = new Entry<T>(account, fetch, clock, staleAfter ?? TimeSpan.FromSeconds(60),
                    (origin, generation) => SaveValue(key, origin, generation),
                    origin => MarkIdle(key, origin));
                if (scope.Values.TryGetValue(key.LocalKey, out var snapshot))
                    entry.Seed(snapshot, scope.PersistedKeys.Contains(key.LocalKey));
                entries[key] = entry;
            }
            else
            {
                entry = (Entry<T>)found;
                if (updateFetcher) entry.SetFetcher(fetch);
            }
            observation = entry.Subscribe(scheduler, scopeToken, out refresh);
            idleEntries.Remove(key);
        }
        observation.Activate(autoRefresh && refresh);
        return observation;
    }

    // 将停播后的权威回读与现有详情订阅共享。先作废旧 GET，再显式等待一次读取，避免同步返回时二次取数。
    internal async Task<MediaItem?> ReloadDetailAsync(AccountSession account, string id,
        Func<CancellationToken, Task<MediaItem>> fetch, Func<CancellationToken, Task<MediaItem>> reload, CancellationToken token)
    {
        var key = new QueryKey(account.Scope, "detail", id);
        using var query = Subscribe(key, account, fetch, null, true, autoRefresh: false, token, out _);
        await query.ReloadAsync(reload).ConfigureAwait(false);
        return query.Error is null && query.Current?.Id == id ? query.Current : null;
    }

    private void MarkIdle<T>(QueryKey key, Entry<T> origin)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var current) || !ReferenceEquals(current, origin) || !origin.IsIdle) return;
            if (idleEntries.Contains(key)) return;
            idleEntries.AddLast(key);
            if (idleEntries.Count <= MaxIdleEntries) return;
            var oldest = idleEntries.First!.Value;
            idleEntries.RemoveFirst();
            entries.Remove(oldest, out var evicted);
            evicted!.Dispose();
        }
    }

    public async Task<T> FetchAsync<T>(QueryKey key, AccountSession account, Func<CancellationToken, Task<T>> fetch,
        CancellationToken token, bool refresh = false, bool updateFetcher = true)
    {
        using var query = Subscribe(key, account, fetch, null, updateFetcher, autoRefresh: false, token, out var stale);
        if (refresh || !query.IsInitialized) await query.RefreshAsync(token).ConfigureAwait(false);
        else if (stale) _ = Entry<T>.Start(query);
        if (query.Error is { } error) throw new AppException(error);
        return query.Current!;
    }

    public void Invalidate(Func<QueryKey, bool> predicate) => Invalidate(predicate, refresh: true);
    internal void Invalidate(Func<QueryKey, bool> predicate, bool refresh)
    {
        IEntry[] targets;
        lock (gate) targets = entries.Where(pair => predicate(pair.Key)).Select(pair => pair.Value).ToArray();
        foreach (var entry in targets) entry.Invalidate(refresh);
    }

    internal MediaItem? FindItem(AccountSession account, string itemId)
    {
        lock (gate)
        {
            if (disposed || account.Token.IsCancellationRequested) return null;
            foreach (var entry in entries.Values)
            {
                if (!ReferenceEquals(entry.Account, account)) continue;
                var match = entry switch
                {
                    Entry<MediaItem> detail when detail.Current?.Id == itemId => detail.Current,
                    Entry<ImmutableArray<MediaItem>> list when !list.Current.IsDefault => list.Current.FirstOrDefault(item => item.Id == itemId),
                    Entry<QueryPage<MediaItem>> page => page.Current?.Items.FirstOrDefault(item => item.Id == itemId),
                    _ => null,
                };
                if (match is not null) return match;
            }
            return GetScope(account.Scope).Values.Values.SelectMany(snapshot => snapshot.Items).FirstOrDefault(item => item.Id == itemId);
        }
    }

    internal void UpdateProgress(AccountSession account, MediaProgress progress)
    {
        lock (gate)
        {
            if (disposed || account.Token.IsCancellationRequested) return;
            var scope = GetScope(account.Scope);
            if (scope.Clearing || ReferenceEquals(scope.ClearedAccount, account)) return;
            foreach (var (key, entry) in entries)
            {
                if (!ReferenceEquals(entry.Account, account)) continue;
                switch (entry)
                {
                    case Entry<ImmutableArray<MediaItem>> list when key.Kind is "latest" or "hero":
                        list.Update(progress.Apply);
                        break;
                    case Entry<QueryPage<MediaItem>> page when key.Kind is "library-first" or "library" or "search" or "episodes":
                        page.Update(progress.Apply);
                        break;
                    case Entry<MediaItem> detail when key.Kind == "detail" && key.Args == progress.ItemId:
                        detail.Update(progress.Apply);
                        break;
                }
            }
            // 包括尚未订阅或已被 LRU 淘汰的首屏。局部修改不能延长整行的网络新鲜期。
            var changed = false;
            foreach (var (key, snapshot) in scope.Values)
            {
                if (key == "continue|") continue;
                var items = progress.Apply(snapshot.Items);
                if (items == snapshot.Items) continue;
                scope.Values[key] = snapshot with { Items = items };
                scope.PersistedKeys.Remove(key);
                changed = true;
            }
            if (changed) ScheduleWrite(scope);
        }
    }

    internal void InvalidateResume(AccountSession account)
    {
        lock (gate)
        {
            if (disposed || account.Token.IsCancellationRequested) return;
            var scope = GetScope(account.Scope);
            // 先取消旧请求。与快照移除共用锁，避免正在结束的 GET 在两步之间回写。
            foreach (var (key, entry) in entries)
                if (ReferenceEquals(entry.Account, account) && key.Kind is "continue" or "recent") entry.Invalidate(false);
            // 继续观看的成员和次序都可能改变，退出时不得再写出已失效的旧行。
            if (scope.Values.Remove("continue|"))
            {
                scope.PersistedKeys.Remove("continue|");
                ScheduleWrite(scope);
            }
        }
    }

    public Task ClearAsync(string scope, CancellationToken cancellationToken = default) => Remove(scope, true, cancellationToken);
    public Task ResetAsync(string scope, CancellationToken cancellationToken = default) => Remove(scope, false, cancellationToken);

    private Task Remove(string name, bool clear, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var scope = GetScope(name);
            var generation = ++scope.Generation;
            scope.Values.Clear();
            scope.WrittenRevision = scope.Revision;
            scope.PersistedKeys.Clear();
            scope.Pending?.Cancel();
            scope.Pending = null;
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scope.Barrier = barrier.Task;
            scope.Clearing = clear;
            var affected = entries.Where(pair => pair.Key.Scope == name).Select(pair => pair.Value).ToArray();
            if (clear)
            {
                scope.ClearedAccount = scope.Account;
                foreach (var key in entries.Keys.Where(key => key.Scope == name).ToArray())
                {
                    entries.Remove(key);
                    idleEntries.Remove(key);
                }
                foreach (var entry in affected) entry.Dispose();
            }
            else foreach (var entry in affected) entry.Reset();
            var operation = RemoveCoreAsync(scope, generation, clear, barrier, affected);
            Track(operation);
            return operation;
        }
    }

    private async Task RemoveCoreAsync(ScopeState scope, long generation, bool clear, TaskCompletionSource barrier, IEntry[] affected)
    {
        try
        {
            // 接受删除后等待旧写入结束再删除，取消调用方不会留下旧文件。
            await scope.Io.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { lock (gate) if (scope.Generation == generation) persistence.Delete(scope.Name); }
            finally { scope.Io.Release(); }
        }
        finally
        {
            lock (gate) if (scope.Generation == generation) scope.Clearing = false;
            barrier.TrySetResult();
            // Reset 已清空活跃页面，即使快照文件被占用也要让它们重新取数。
            if (!clear)
            {
                bool current;
                lock (gate) current = !disposed && scope.Generation == generation;
                if (current) foreach (var entry in affected) entry.Invalidate();
            }
        }
    }

    internal void Preload(string scope)
    {
        lock (gate) if (disposed || scopes.ContainsKey(scope)) return;
        var values = persistence.Load(scope);
        // 读取期间可能已有观察或清理创建了作用域，不能用旧快照覆盖它。
        lock (gate)
        {
            if (!disposed && !scopes.ContainsKey(scope)) scopes.Add(scope, new(scope, values));
        }
    }

    private ScopeState GetScope(string scope)
    {
        if (!scopes.TryGetValue(scope, out var state))
            scopes[scope] = state = new(scope, persistence.Load(scope));
        return state;
    }

    private void SaveValue<T>(QueryKey key, Entry<T> origin, long requestGeneration)
    {
        if (!key.Persist) return;
        lock (gate)
        {
            // 网络返回到进入持久化锁之间，进度可能已更新。始终取本次请求目前可发布的值。
            if (disposed || !entries.TryGetValue(key, out var entry) || !ReferenceEquals(entry, origin) ||
                !origin.TryGetValue(requestGeneration, out var value)) return;
            var snapshot = value switch
            {
                ImmutableArray<MediaLibrary> libraries => new QuerySnapshot { Kind = "libraries", Libraries = libraries, UpdatedAt = clock.GetUtcNow() },
                ImmutableArray<MediaItem> items => new QuerySnapshot { Kind = "items", Items = items, UpdatedAt = clock.GetUtcNow() },
                QueryPage<MediaItem> page => new QuerySnapshot { Kind = "page", Items = page.Items, TotalCount = page.TotalCount, HasMore = page.HasMore, NextOffset = page.NextOffset, UpdatedAt = clock.GetUtcNow() },
                _ => null,
            };
            if (snapshot is null) return;
            var scope = GetScope(key.Scope);
            scope.Values[key.LocalKey] = snapshot;
            scope.PersistedKeys.Remove(key.LocalKey);
            ScheduleWrite(scope);
        }
    }

    private void ScheduleWrite(ScopeState scope)
    {
        scope.Revision++;
        scope.Pending?.Cancel();
        var cancellation = new CancellationTokenSource();
        scope.Pending = cancellation;
        Track(WriteLaterAsync(scope, scope.Generation, cancellation, cancellation.Token));
    }

    private async Task WriteLaterAsync(ScopeState scope, long generation, CancellationTokenSource cancellation, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), clock, token).ConfigureAwait(false);
            await WriteScopeAsync(scope, generation, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (AppException) { /* 落盘失败不改变已加载的读取状态。 */ }
        catch (IOException) { }
        finally
        {
            lock (gate) if (ReferenceEquals(scope.Pending, cancellation)) scope.Pending = null;
            cancellation.Dispose();
        }
    }

    private async Task WriteScopeAsync(ScopeState scope, long generation, CancellationToken token)
    {
        Task barrier;
        lock (gate)
        {
            if (disposed || scope.Generation != generation) return;
            barrier = scope.Barrier;
        }
        await barrier.WaitAsync(token).ConfigureAwait(false);
        await scope.Io.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Dictionary<string, QuerySnapshot> values;
            long revision;
            lock (gate)
            {
                if (disposed || scope.Generation != generation || !scope.NeedsWrite) return;
                revision = scope.Revision;
                values = new(scope.Values, StringComparer.Ordinal);
            }
            await writer(scope.Name, values, token).ConfigureAwait(false);
            // 只确认本次写出的版本，写入过程中收到的新结果仍需保存。
            lock (gate) if (scope.Generation == generation) scope.WrittenRevision = revision;
        }
        finally { scope.Io.Release(); }
    }

    public Task FlushAsync(CancellationToken token = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var saved = scopes.Values.Where(scope => scope.NeedsWrite).Select(scope => (scope, scope.Generation)).ToArray();
            var operation = FlushCoreAsync(saved, token);
            Track(operation);
            return operation;
        }
    }
    private async Task FlushCoreAsync((ScopeState Scope, long Generation)[] saved, CancellationToken token)
    {
        foreach (var item in saved) await WriteScopeAsync(item.Scope, item.Generation, token).ConfigureAwait(false);
    }
    private void Track(Task task) { writes.Add(task); _ = ForgetAsync(task); }
    private async Task ForgetAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception exception) when (exception is OperationCanceledException or AppException or IOException or UnauthorizedAccessException) { }
        finally { lock (gate) writes.Remove(task); }
    }

    public void Dispose()
    {
        IEntry[] all;
        lock (gate)
        {
            if (disposed) return;
            disposed = true; all = entries.Values.ToArray(); entries.Clear(); idleEntries.Clear();
            foreach (var scope in scopes.Values) { scope.Pending?.Cancel(); scope.Pending = null; }
        }
        foreach (var entry in all) entry.Dispose();
    }
    public ValueTask DisposeAsync()
    {
        Dispose();
        lock (gate)
        {
            disposal ??= DrainAsync(writes.ToArray(), scopes.Values.ToArray());
            return new(disposal);
        }
    }
    private static async Task DrainAsync(Task[] pending, ScopeState[] ownedScopes)
    {
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception exception) when (exception is OperationCanceledException or AppException or IOException or UnauthorizedAccessException) { }
        finally { foreach (var scope in ownedScopes) scope.Dispose(); }
    }

    private sealed class ScopeState(string name, Dictionary<string, QuerySnapshot> values) : IDisposable
    {
        public string Name { get; } = name;
        public Dictionary<string, QuerySnapshot> Values { get; } = values;
        public HashSet<string> PersistedKeys { get; } = new(values.Keys, StringComparer.Ordinal);
        public SemaphoreSlim Io { get; } = new(1, 1);
        public long Generation { get; set; }
        public long Revision { get; set; }
        public long WrittenRevision { get; set; }
        public bool NeedsWrite => Revision != WrittenRevision;
        public CancellationTokenSource? Pending { get; set; }
        public Task Barrier { get; set; } = Task.CompletedTask;
        public AccountSession? Account { get; set; }
        public AccountSession? ClearedAccount { get; set; }
        public bool Clearing { get; set; }
        public void Dispose() => Io.Dispose();
    }

    private interface IEntry : IDisposable
    {
        AccountSession Account { get; }
        ImmutableArray<MediaItem> PersistedHomeItems { get; }
        void Invalidate(bool refresh = true);
        void Reset();
    }
    private sealed class Entry<T>(AccountSession account, Func<CancellationToken, Task<T>> fetch, TimeProvider clock,
        TimeSpan staleAfter, Action<Entry<T>, long> save, Action<Entry<T>> markIdle) : IEntry
    {
        private readonly object sync = new();
        private readonly List<Observation> observers = [];
        private readonly CancellationToken accountToken = account.Token;
        private T? value;
        private AppError? error;
        private bool initialized, ended, persistedOrigin;
        private DateTimeOffset updated;
        private Flight? active;
        private long generation;
        private Func<CancellationToken, Task<T>> loader = fetch;
        public AccountSession Account => account;
        public T? Current { get { lock (sync) return value; } }
        public bool IsIdle { get { lock (sync) return !ended && observers.Count == 0; } }
        public ImmutableArray<MediaItem> PersistedHomeItems
        {
            get
            {
                lock (sync)
                    return !ended && !accountToken.IsCancellationRequested && persistedOrigin && value is ImmutableArray<MediaItem> items
                        ? items : [];
            }
        }
        public void SetFetcher(Func<CancellationToken, Task<T>> next) { lock (sync) loader = next; }
        public bool TryGetValue(long expected, out T? result)
        {
            lock (sync)
            {
                result = value;
                return !ended && active is { } operation && operation.Generation == expected && !operation.Token.IsCancellationRequested;
            }
        }

        public void Update(Func<T, T> change)
        {
            lock (sync)
            {
                if (ended || accountToken.IsCancellationRequested) return;
                if (active is { } pending) (pending.Updates ??= []).Add(change);
                if (!initialized || value is null) return;
                var updatedValue = change(value);
                if (EqualityComparer<T>.Default.Equals(value, updatedValue)) return;
                value = updatedValue;
                persistedOrigin = false;
            }
            Notify();
        }
        public void Seed(QuerySnapshot snapshot, bool persisted)
        {
            object? seed = snapshot.Kind switch { "libraries" => snapshot.Libraries, "items" => snapshot.Items, "page" => new QueryPage<MediaItem>(snapshot.Items, snapshot.TotalCount, snapshot.HasMore) { NextOffset = snapshot.NextOffset }, _ => null };
            if (seed is not T typed) return;
            lock (sync) { value = typed; initialized = true; updated = snapshot.UpdatedAt; persistedOrigin = persisted; }
        }
        public Observation Subscribe(IUiScheduler scheduler, CancellationToken scope, out bool refresh)
        {
            lock (sync)
            {
                if (ended) throw new OperationCanceledException(accountToken);
                var query = new Observation(this, scheduler, scope, accountToken);
                observers.Add(query);
                refresh = !initialized || clock.GetUtcNow() - updated >= staleAfter;
                return query;
            }
        }
        public static async Task Start(Observation query)
        { try { await query.RefreshAsync().ConfigureAwait(false); } catch (OperationCanceledException) { } catch (ObjectDisposedException) { } }
        public Task RefreshAsync(CancellationToken token) => RefreshAsync(null, token);
        private Task RefreshAsync(Func<CancellationToken, Task<T>>? replace, CancellationToken token)
        {
            Flight operation;
            var start = false;
            lock (sync)
            {
                token.ThrowIfCancellationRequested();
                if (ended || accountToken.IsCancellationRequested) throw new OperationCanceledException(accountToken);
                if (replace is not null || active is null || active.Token.IsCancellationRequested)
                {
                    StopLocked();
                    if (replace is not null) updated = DateTimeOffset.MinValue;
                    active = new(++generation, replace ?? loader, accountToken);
                    start = true;
                }
                operation = active;
            }
            if (start) { Notify(); _ = LoadAsync(operation); }
            return operation.Completion.Task.WaitAsync(token);
        }
        private async Task LoadAsync(Flight operation)
        {
            var cancelled = false;
            try
            {
                var result = await operation.Loader(operation.Token).ConfigureAwait(false);
                operation.Token.ThrowIfCancellationRequested();
                lock (sync)
                {
                    if (ended || !ReferenceEquals(active, operation) || operation.Token.IsCancellationRequested)
                        throw new OperationCanceledException(operation.Token);
                    if (operation.Updates is not null && result is not null)
                        foreach (var change in operation.Updates) result = change(result);
                    value = result; initialized = true; error = null; updated = clock.GetUtcNow(); persistedOrigin = false;
                }
                save(this, operation.Generation);
            }
            catch (OperationCanceledException) when (operation.Token.IsCancellationRequested || accountToken.IsCancellationRequested)
            { cancelled = true; }
            catch (Exception exception)
            {
                lock (sync)
                    if (!ended && ReferenceEquals(active, operation) && !operation.Token.IsCancellationRequested)
                        error = exception is AppException app ? app.Error : new(AppErrorKind.Network, ErrorCodes.NetworkUnavailable, "数据暂时无法加载，请重试。", true);
                cancelled = operation.Token.IsCancellationRequested;
            }
            finally
            {
                bool current;
                lock (sync) { current = ReferenceEquals(active, operation); if (current) active = null; }
                if (current) Notify();
                if (cancelled) operation.Completion.TrySetCanceled(operation.Token); else operation.Completion.TrySetResult();
                operation.Dispose();
            }
        }
        private void StopLocked()
        {
            if (active is not { } operation) return;
            active = null;
            operation.Cancellation.Cancel();
            operation.Completion.TrySetCanceled(operation.Token);
        }
        private void Notify()
        {
            Observation[] all;
            lock (sync) all = observers.ToArray();
            foreach (var observer in all) observer.Notify();
        }
        private void Release(Observation query)
        {
            lock (sync)
            {
                if (!observers.Remove(query) || observers.Count != 0) return;
                StopLocked();
            }
            markIdle(this);
        }
        public void Invalidate(bool refresh)
        {
            Observation[] all;
            lock (sync)
            {
                if (ended) return;
                StopLocked();
                updated = DateTimeOffset.MinValue;
                all = refresh ? observers.ToArray() : [];
            }
            foreach (var observer in all) _ = Start(observer);
        }
        public void Reset()
        {
            lock (sync) { StopLocked(); value = default; initialized = false; error = null; updated = DateTimeOffset.MinValue; persistedOrigin = false; }
            Notify();
        }
        public void Dispose()
        {
            Observation[] all;
            lock (sync) { if (ended) return; ended = true; persistedOrigin = false; StopLocked(); all = observers.ToArray(); }
            foreach (var observer in all) observer.End();
        }
        private sealed class Flight : IDisposable
        {
            public long Generation { get; }
            public CancellationTokenSource Cancellation { get; }
            public CancellationToken Token { get; }
            public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Func<CancellationToken, Task<T>> Loader { get; }
            public List<Func<T, T>>? Updates { get; set; }
            public Flight(long generation, Func<CancellationToken, Task<T>> loader, CancellationToken account)
            { Generation = generation; Cancellation = CancellationTokenSource.CreateLinkedTokenSource(account); Token = Cancellation.Token; Loader = loader; }
            public void Dispose() => Cancellation.Dispose();
        }
        public sealed class Observation : IQuery<T>
        {
            private readonly Entry<T> entry;
            private readonly IUiScheduler scheduler;
            private readonly CancellationTokenSource lifetime;
            private readonly CancellationToken token;
            private CancellationTokenRegistration registration;
            private int disposed;
            private int notificationQueued;
            public Observation(Entry<T> entry, IUiScheduler scheduler, CancellationToken scope, CancellationToken account)
            { this.entry = entry; this.scheduler = scheduler; lifetime = CancellationTokenSource.CreateLinkedTokenSource(scope, account); token = lifetime.Token; }
            public void Activate(bool refresh)
            {
                registration = token.Register(() => entry.Release(this));
                if (refresh) _ = Start(this);
            }
            public T? Current { get { lock (entry.sync) return entry.value; } }
            public bool IsInitialized { get { lock (entry.sync) return entry.initialized; } }
            public AppError? Error { get { lock (entry.sync) return entry.error; } }
            public bool IsRefreshing { get { lock (entry.sync) return entry.active is not null; } }
            public event EventHandler? Updated;
            public Task ReloadAsync(Func<CancellationToken, Task<T>> fetch) => entry.RefreshAsync(fetch, token);
            public Task RefreshAsync(CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                token.ThrowIfCancellationRequested();
                var work = entry.RefreshAsync(token);
                return cancellationToken.CanBeCanceled ? work.WaitAsync(cancellationToken) : work;
            }
            public void Notify()
            {
                if (Volatile.Read(ref disposed) != 0 || token.IsCancellationRequested || Interlocked.Exchange(ref notificationQueued, 1) != 0) return;
                if (!scheduler.TryEnqueue(() =>
                {
                    Interlocked.Exchange(ref notificationQueued, 0);
                    if (Volatile.Read(ref disposed) == 0 && !token.IsCancellationRequested) Updated?.Invoke(this, EventArgs.Empty);
                })) Interlocked.Exchange(ref notificationQueued, 0);
            }
            public void End() { if (Volatile.Read(ref disposed) == 0) { try { lifetime.Cancel(); } catch (ObjectDisposedException) { } } }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                Updated = null; lifetime.Cancel(); registration.Dispose(); entry.Release(this); lifetime.Dispose();
            }
        }
    }
}
