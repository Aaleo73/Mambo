using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Mambo.App.ViewModels;

/// <summary>整页追加或刷新截短时只通知一次；不用 Reset，以免回收还在视口里的卡片。</summary>
internal sealed partial class CardCollection : ObservableCollection<MediaCardViewModel>
{
    private static readonly PropertyChangedEventArgs CountChanged = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChanged = new("Item[]");

    public void Append(List<MediaCardViewModel> page)
    {
        if (page.Count == 0) return;
        CheckReentrancy();
        var index = Count;
        ((List<MediaCardViewModel>)Items).AddRange(page);
        NotifyRange(NotifyCollectionChangedAction.Add, page, index);
    }

    public void RemoveTail(int start)
    {
        if (start == Count) return;
        CheckReentrancy();
        var cards = (List<MediaCardViewModel>)Items;
        var removed = cards.GetRange(start, Count - start);
        cards.RemoveRange(start, removed.Count);
        NotifyRange(NotifyCollectionChangedAction.Remove, removed, start);
    }

    private void NotifyRange(NotifyCollectionChangedAction action, List<MediaCardViewModel> changed, int index)
    {
        OnPropertyChanged(CountChanged);
        OnPropertyChanged(IndexerChanged);
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(action, changed, index));
    }
}
