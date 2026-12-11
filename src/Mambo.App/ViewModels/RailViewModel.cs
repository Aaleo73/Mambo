using System.Collections.Immutable;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mambo.App.Shell;
using Mambo.Core.Contracts;

namespace Mambo.App.ViewModels;

/// <summary>首页的一行卡片：独立加载、独立失败、独立重试。</summary>
public sealed partial class RailViewModel : ObservableObject, IDisposable
{
    private readonly IQuery<ImmutableArray<MediaItem>> query;
    private readonly CardContext context;
    private readonly Action? openLink;
    private readonly CardActions? actions;
    private ImmutableArray<MediaItem> lastItems;

    public RailViewModel(string title, IQuery<ImmutableArray<MediaItem>> query, CardContext context, bool landscape, string? linkText = null, Action? openLink = null)
    {
        Title = title;
        this.query = query;
        this.context = context;
        IsLandscape = landscape;
        LinkText = linkText ?? "";
        this.openLink = openLink;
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

    public string Title { get; }
    public string LinkText { get; }
    public bool HasLink => openLink is not null && LinkText.Length > 0;
    public bool HasNoLink => !HasLink;
    /// <summary>标题本身就是链接，读屏时把动作一并念出来。</summary>
    public string LinkName => $"{Title}，{LinkText}";
    public string ScrollLeftName => $"向左滚动 {Title}";
    public string ScrollRightName => $"向右滚动 {Title}";
    public bool IsLandscape { get; }
    public ObservableCollection<MediaCardViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial bool HasError { get; private set; }

    [ObservableProperty]
    public partial string ErrorText { get; private set; } = "";

    /// <summary>加载中、出错或有内容时显示；成功但为空时整行隐藏。</summary>
    [ObservableProperty]
    public partial bool IsVisible { get; private set; } = true;

    [ObservableProperty]
    public partial bool HasItems { get; private set; }

    public void Retry() => _ = RefreshAsync();

    public async Task RefreshAsync()
    {
        try { await query.RefreshAsync(); }
        catch (OperationCanceledException) { }
    }

    public void OpenLink() => openLink?.Invoke();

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
            HasItems = Items.Count > 0;
            IsVisible = IsLoading || HasError || HasItems;
            return;
        }
    }

    private void OnRemoveReverted(string itemId)
    {
        lastItems = default;
        Apply();
        _ = RefreshAsync();
    }

    private void Apply()
    {
        var items = query.ItemsOrEmpty();
        if (items != lastItems)
        {
            SyncItems(items);
            lastItems = items;
        }
        IsLoading = !query.IsInitialized && query.Error is null;
        HasError = query.Error is not null && Items.Count == 0;
        ErrorText = query.Error?.Message ?? "";
        HasItems = Items.Count > 0;
        IsVisible = IsLoading || HasError || HasItems;
    }

    // 原地对账并按展示字段比较，避免刷新生成新 record 引起其余卡片重建与封面闪烁。
    private void SyncItems(ImmutableArray<MediaItem> raw)
    {
        var next = new List<MediaCardViewModel>(raw.Length);
        var nextIds = new HashSet<string>(raw.Length, StringComparer.Ordinal);
        foreach (var item in raw)
        {
            if (actions?.IsRemovingRecent(item.Id) == true) continue;
            if (nextIds.Add(item.Id)) next.Add(new MediaCardViewModel(item, context, IsLandscape));
        }

        var captured = false;
        void CaptureShift()
        {
            if (captured) return;
            captured = true;
            BeforeItemsShift?.Invoke();
        }

        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (nextIds.Contains(Items[i].Id)) continue;
            CaptureShift();
            Items.RemoveAt(i);
        }

        for (var i = 0; i < next.Count; i++)
        {
            var incoming = next[i];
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
                CaptureShift();
                Items.Move(existing, i);
                if (!current.HasSameDisplay(incoming)) Items[i] = incoming;
            }
            else
            {
                if (i < Items.Count) CaptureShift();
                Items.Insert(i, incoming);
            }
        }
    }
}
