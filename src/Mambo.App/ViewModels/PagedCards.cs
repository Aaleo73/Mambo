using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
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
    private readonly CardCollection cards = [];
    private long itemsGeneration;
    private int processedItemCount;
    internal long ExistingCardsInspected { get; private set; }
    internal long CreatedCardCount { get; private set; }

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

    public event Action? BeforeItemsShift;

    public ObservableCollection<MediaCardViewModel> Items => cards;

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
            BeforeItemsShift?.Invoke();
            Items.RemoveAt(i);
            ids.Remove(itemId);
            IsEmpty = query.IsInitialized && query.Error is null && Items.Count == 0;
            return;
        }
    }

    private void OnRemoveReverted(string itemId)
    {
        Apply(reconcile: true);
        _ = RefreshAsync();
    }

    private void Apply(bool reconcile = false)
    {
        var snapshot = query.ItemsSnapshot;
        var items = snapshot.Items;
        var replace = reconcile || itemsGeneration != snapshot.Generation;
        if (replace && cards.Count > 0)
        {
            SyncItems(items);
        }
        else
        {
            var start = replace ? 0 : processedItemCount;
            if (start < items.Length)
            {
                var page = new List<MediaCardViewModel>(items.Length - start);
                for (var i = start; i < items.Length; i++)
                {
                    var item = items[i];
                    if (actions?.IsRemovingRecent(item.Id) != true && ids.Add(item.Id)) page.Add(CreateCard(item));
                }
                cards.Append(page);
            }
        }
        itemsGeneration = snapshot.Generation;
        // Raw positions include filtered-out and duplicate rows, unlike the displayed item count.
        processedItemCount = items.Length;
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

    private MediaCardViewModel CreateCard(MediaItem item)
    {
        CountCreatedCard();
        return new(item, context, landscape);
    }

    [Conditional("MAMBO_DIAGNOSTICS")]
    private void CountCreatedCard() => CreatedCardCount++;

    [Conditional("MAMBO_DIAGNOSTICS")]
    private void CountExistingCardInspection() => ExistingCardsInspected++;

    // 原地对账并按展示字段比较，避免刷新生成新 record 引起其余卡片重建与封面闪烁。
    private void SyncItems(ImmutableArray<MediaItem> raw)
    {
        // 局部更新保留顺序，避免为数千张已有卡片重建 ID 集合与中间列表。
        if (actions is null && cards.Count == raw.Length)
        {
            var i = 0;
            for (; i < raw.Length; i++)
            {
                CountExistingCardInspection();
                if (cards[i].Id != raw[i].Id) break;
                UpdateCard(i, raw[i]);
            }
            if (i == raw.Length) return;
        }
        var seen = new HashSet<string>(raw.Length, StringComparer.Ordinal);
        var distinct = new List<MediaItem>(raw.Length);
        foreach (var item in raw)
        {
            if (actions?.IsRemovingRecent(item.Id) == true) continue;
            if (seen.Add(item.Id)) distinct.Add(item);
        }
        var captured = false;
        void CaptureShift()
        {
            if (captured) return;
            captured = true;
            BeforeItemsShift?.Invoke();
        }

        // 深滚后刷新通常只返回首页，不让几千次 RemoveAt 分别穿过 WinRT 绑定。
        var retained = cards.Count;
        while (retained > 0)
        {
            CountExistingCardInspection();
            if (seen.Contains(cards[retained - 1].Id)) break;
            retained--;
        }
        if (retained < cards.Count)
        {
            CaptureShift();
            cards.RemoveTail(retained);
        }
        for (var i = retained - 2; i >= 0; i--)
        {
            CountExistingCardInspection();
            if (seen.Contains(Items[i].Id)) continue;
            CaptureShift();
            Items.RemoveAt(i);
        }
        for (var i = 0; i < distinct.Count; i++)
        {
            var item = distinct[i];
            if (i < Items.Count)
            {
                CountExistingCardInspection();
                if (Items[i].Id == item.Id)
                {
                    UpdateCard(i, item);
                    continue;
                }
            }
            var existing = -1;
            for (var j = i + 1; j < Items.Count; j++)
            {
                CountExistingCardInspection();
                if (Items[j].Id == item.Id) { existing = j; break; }
            }
            if (existing >= 0)
            {
                CaptureShift();
                Items.Move(existing, i);
                UpdateCard(i, item);
            }
            else
            {
                if (i < Items.Count) CaptureShift();
                Items.Insert(i, CreateCard(item));
            }
        }
        ids.Clear();
        foreach (var id in seen) ids.Add(id);
    }

    private void UpdateCard(int index, MediaItem item)
    {
        var current = Items[index];
        if (ReferenceEquals(current.Item, item)) return;
        var incoming = CreateCard(item);
        if (!current.HasSameDisplay(incoming)) Items[index] = incoming;
    }
}
