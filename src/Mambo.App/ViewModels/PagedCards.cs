using System.Collections.Immutable;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mambo.App.Shell;
using Mambo.Core.Contracts;

namespace Mambo.App.ViewModels;

/// <summary>
/// 把分页观察同步成卡片集合：追加页只追加，刷新才重建；按 id 去重。
/// 首屏失败与后续页失败分开表示，便于显示"重试"与"重试加载"。
/// </summary>
public sealed partial class PagedCards : ObservableObject, IDisposable
{
    private readonly IPagedQuery<MediaItem> query;
    private readonly CardContext context;
    private readonly bool landscape;
    private readonly CardActions? actions;
    private readonly HashSet<string> ids = new(StringComparer.Ordinal);

    public PagedCards(IPagedQuery<MediaItem> query, CardContext context, bool landscape)
    {
        this.query = query;
        this.context = context;
        this.landscape = landscape;
        actions = context == CardContext.ContinueWatching ? CardActions.Current : null;
        try
        {
            query.Updated += OnUpdated;
            if (actions is not null)
            {
                actions.RecentRemovedOptimistically += OnOptimisticRemoval;
                actions.RecentRemoveReverted += OnRemoveReverted;
            }
            Apply();
        }
        catch
        {
            FailedConstruction.Release(
                () => query.Updated -= OnUpdated,
                () =>
                {
                    if (actions is null) return;
                    actions.RecentRemovedOptimistically -= OnOptimisticRemoval;
                    actions.RecentRemoveReverted -= OnRemoveReverted;
                },
                query.Dispose);
            throw;
        }
    }

    public event Action? BeforeItemRemoved;

    public ObservableCollection<MediaCardViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsInitialized { get; private set; }

    [ObservableProperty]
    public partial bool IsLoadingFirst { get; private set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; private set; }

    [ObservableProperty]
    public partial bool HasMore { get; private set; }

    [ObservableProperty]
    public partial bool HasError { get; private set; }

    [ObservableProperty]
    public partial bool HasMoreError { get; private set; }

    [ObservableProperty]
    public partial string ErrorText { get; private set; } = "";

    [ObservableProperty]
    public partial int? TotalCount { get; private set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    public async Task LoadMoreAsync()
    {
        if (!query.HasMore || query.IsLoading) return;
        try { await query.LoadMoreAsync(); }
        catch (OperationCanceledException) { }
    }

    public async Task RefreshAsync()
    {
        try { await query.RefreshAsync(); }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        query.Updated -= OnUpdated;
        if (actions is not null)
        {
            actions.RecentRemovedOptimistically -= OnOptimisticRemoval;
            actions.RecentRemoveReverted -= OnRemoveReverted;
        }
        query.Dispose();
    }

    private void OnUpdated(object? sender, EventArgs e) => Apply();

    private void OnOptimisticRemoval(string itemId)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id != itemId) continue;
            BeforeItemRemoved?.Invoke();
            Items.RemoveAt(i);
            ids.Remove(itemId);
            IsEmpty = query.IsInitialized && query.Error is null && Items.Count == 0;
            return;
        }
    }

    private void OnRemoveReverted(string itemId) => _ = RefreshAsync();

    private void Apply()
    {
        var items = query.Items.IsDefault ? [] : query.Items;
        var fastAppend = actions is null && Items.Count <= items.Length;
        for (var i = 0; fastAppend && i < Items.Count; i++)
            if (!ReferenceEquals(Items[i].Item, items[i]) && Items[i].Item != items[i]) fastAppend = false;
        if (fastAppend)
        {
            for (var i = Items.Count; i < items.Length; i++)
                if (ids.Add(items[i].Id)) Items.Add(new MediaCardViewModel(items[i], context, landscape));
        }
        else
        {
            SyncItems(items);
        }
        IsInitialized = query.IsInitialized;
        IsLoadingFirst = !query.IsInitialized && query.Error is null;
        IsLoadingMore = query.IsInitialized && query.IsLoading && !query.IsRefreshing;
        HasMore = query.HasMore;
        HasError = query.Error is not null && Items.Count == 0;
        HasMoreError = query.Error is not null && Items.Count > 0;
        ErrorText = query.Error?.Message ?? "";
        TotalCount = query.TotalCount;
        IsEmpty = query.IsInitialized && query.Error is null && Items.Count == 0;
    }

    // 原地对账并按展示字段比较，避免刷新生成新 record 引起其余卡片重建与封面闪烁。
    private void SyncItems(ImmutableArray<MediaItem> raw)
    {
        var seen = new HashSet<string>(raw.Length, StringComparer.Ordinal);
        var distinct = new List<MediaCardViewModel>(raw.Length);
        foreach (var item in raw)
        {
            if (actions?.IsRemovingRecent(item.Id) == true) continue;
            if (seen.Add(item.Id)) distinct.Add(new MediaCardViewModel(item, context, landscape));
        }
        var removingAny = false;
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (seen.Contains(Items[i].Id)) continue;
            if (!removingAny) { removingAny = true; BeforeItemRemoved?.Invoke(); }
            Items.RemoveAt(i);
        }
        for (var i = 0; i < distinct.Count; i++)
        {
            var incoming = distinct[i];
            if (i < Items.Count && Items[i].Id == incoming.Id)
            {
                if (!Items[i].HasSameDisplay(incoming)) Items[i] = incoming;
                continue;
            }
            var existing = -1;
            for (var j = i + 1; j < Items.Count; j++)
                if (Items[j].Id == incoming.Id) { existing = j; break; }
            if (existing >= 0)
            {
                var current = Items[existing];
                Items.Move(existing, i);
                if (!current.HasSameDisplay(incoming)) Items[i] = incoming;
            }
            else
            {
                Items.Insert(i, incoming);
            }
        }
        ids.Clear();
        foreach (var id in seen) ids.Add(id);
    }
}
