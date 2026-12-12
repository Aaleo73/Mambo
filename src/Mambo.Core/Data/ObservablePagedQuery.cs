using System.Collections.Immutable;
using Mambo.Core.Contracts;

namespace Mambo.Core.Data;

public record QueryPage<T>(ImmutableArray<T> Items, int? TotalCount, bool HasMore)
{
    public int? NextOffset { get; init; }
    // 进度修改仍属于同一次列表响应，不能触发从首屏重新分页。多次修改只保留初始引用。
    internal QueryPage<T>? Original { get; init; }
}

/// <summary>共享请求的演示分页；代际校验避免已取消的加载追加到新结果。</summary>
public sealed class ObservablePagedQuery<T> : IPagedQuery<T>
{
    private readonly object gate = new();
    private readonly IUiScheduler scheduler;
    private readonly Func<int, int, CancellationToken, Task<QueryPage<T>>> loader;
    private readonly int pageSize;
    private readonly CancellationTokenSource lifetime;
    private CancellationTokenSource? operationCancellation;
    private Task? active;
    private bool activeRefresh;
    private long generation;
    private bool disposed;
    private bool notificationQueued;
    private ImmutableArray<T> items = [];
    private List<Func<ImmutableArray<T>, ImmutableArray<T>>>? pendingUpdates;
    private long itemsGeneration;
    private QueryPage<T>? lastPage;
    private AppError? error;
    private int? totalCount;
    private bool initialized;
    private bool hasMore = true;
    private bool loading;

    public ObservablePagedQuery(IUiScheduler scheduler,
        Func<int, int, CancellationToken, Task<QueryPage<T>>> loader, int pageSize = 60,
        QueryPage<T>? initial = null, CancellationToken scopeToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 500);
        this.scheduler = scheduler;
        this.loader = loader;
        this.pageSize = pageSize;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(scopeToken);
        if (initial is not null)
        {
            if (initial.Items.IsDefault) throw new ArgumentException("缓存页条目无效。", nameof(initial));
            lastPage = initial;
            items = initial.Items; totalCount = initial.TotalCount; hasMore = initial.HasMore; initialized = true;
        }
    }

    public ImmutableArray<T> Items { get { lock (gate) return items; } }
    public PagedItemsSnapshot<T> ItemsSnapshot { get { lock (gate) return new(items, itemsGeneration); } }
    internal QueryPage<T>? LastPage { get { lock (gate) return lastPage; } }
    public AppError? Error { get { lock (gate) return error; } }
    public int? TotalCount { get { lock (gate) return totalCount; } }
    public bool IsInitialized { get { lock (gate) return initialized; } }
    public bool HasMore { get { lock (gate) return hasMore; } }
    public bool IsLoading { get { lock (gate) return loading; } }
    public bool IsRefreshing { get { lock (gate) return loading && activeRefresh; } }
    public event EventHandler? Updated;

    public Task RefreshAsync(CancellationToken cancellationToken = default) => Begin(true, false, cancellationToken);
    public Task LoadMoreAsync(CancellationToken cancellationToken = default) => Begin(false, false, cancellationToken);
    internal Task ReloadAfterInvalidationAsync() => Begin(true, true, CancellationToken.None);

    // 仅替换已有位置的值，保留分页游标与已见 ID。已经发出的旧请求在发布前也要应用同一批变化。
    internal void UpdateItems(Func<ImmutableArray<T>, ImmutableArray<T>> update)
    {
        lock (gate)
        {
            if (disposed || lifetime.IsCancellationRequested) return;
            if (active is not null) (pendingUpdates ??= []).Add(update);
            var updated = update(items);
            if (updated == items) return;
            items = updated;
            itemsGeneration++;
        }
        Notify();
    }

    private Task Begin(bool refresh, bool replace, CancellationToken cancellationToken)
    {
        TaskCompletionSource completion;
        CancellationTokenSource cancellation;
        long requestGeneration;
        int offset;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            lifetime.Token.ThrowIfCancellationRequested();
            if (active is not null)
            {
                if (!replace && (!refresh || activeRefresh)) return WaitAsync(active, cancellationToken);
                operationCancellation?.Cancel();
            }
            else if (!refresh && initialized && !hasMore) return Task.CompletedTask;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            operationCancellation = cancellation;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            active = completion.Task;
            pendingUpdates = null;
            activeRefresh = refresh;
            requestGeneration = ++generation;
            offset = refresh ? 0 : lastPage?.NextOffset ?? items.Length;
            loading = true;
        }
        Notify();
        _ = LoadCoreAsync(completion, cancellation, requestGeneration, offset, refresh);
        return WaitAsync(completion.Task, cancellationToken);
    }

    private async Task LoadCoreAsync(TaskCompletionSource completion, CancellationTokenSource cancellation,
        long requestGeneration, int offset, bool refresh)
    {
        var cancelled = false;
        try
        {
            var page = await loader(offset, pageSize, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (page.Items.IsDefault || page.Items.Length > pageSize || page.TotalCount < 0 ||
                (page.TotalCount is { } count && (count < offset + page.Items.Length ||
                    page.HasMore != (offset + page.Items.Length < count))) ||
                (page.HasMore && page.Items.IsEmpty && !(page.NextOffset > offset)))
                throw new AppException(new AppError(AppErrorKind.Contract, "demo.invalid_page", "演示分页结果无效。", false));
            lock (gate)
            {
                if (!disposed && !cancellation.IsCancellationRequested && requestGeneration == generation)
                {
                    var incoming = page.Items;
                    if (pendingUpdates is not null)
                        foreach (var update in pendingUpdates) incoming = update(incoming);
                    items = refresh ? incoming : items.AddRange(incoming);
                    if (refresh) itemsGeneration++;
                    lastPage = page;
                    totalCount = page.TotalCount;
                    hasMore = page.HasMore;
                    initialized = true;
                    error = null;
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception exception)
        {
            cancelled = cancellation.IsCancellationRequested;
            lock (gate)
            {
                if (!disposed && !cancellation.IsCancellationRequested && requestGeneration == generation) error = exception is AppException app ? app.Error :
                    new AppError(AppErrorKind.Network, ErrorCodes.NetworkUnavailable, "数据暂时无法加载，请重试。", true);
            }
        }
        finally
        {
            lock (gate)
            {
                if (requestGeneration == generation)
                {
                    active = null;
                    pendingUpdates = null;
                    operationCancellation = null;
                    loading = false;
                }
            }
            Notify();
            if (cancelled) completion.TrySetCanceled(cancellation.Token);
            else completion.TrySetResult();
            cancellation.Dispose();
        }
    }

    private void Notify()
    {
        lock (gate)
        {
            if (disposed || notificationQueued) return;
            notificationQueued = true;
        }
        if (!scheduler.TryEnqueue(() =>
        {
            lock (gate)
            {
                notificationQueued = false;
                if (disposed) return;
            }
            Updated?.Invoke(this, EventArgs.Empty);
        }))
        {
            lock (gate) notificationQueued = false;
        }
    }

    private static Task WaitAsync(Task task, CancellationToken cancellationToken) =>
        cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            loading = false;
            generation++;
            Updated = null;
            lifetime.Cancel();
            operationCancellation?.Cancel();
        }
        lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
