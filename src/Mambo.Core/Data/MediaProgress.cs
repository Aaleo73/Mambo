using System.Collections.Immutable;
using Mambo.Core.Contracts;

namespace Mambo.Core.Data;

/// <summary>已确认的单项用户状态。清除续播只确定位置归零和未看，保留其余已知信息。</summary>
internal readonly record struct MediaProgress(string ItemId, UserDataState? State)
{
    internal MediaItem Apply(MediaItem item)
    {
        if (item.Id != ItemId) return item;
        var data = State ?? item.UserData with { PlaybackPositionTicks = 0, Played = false };
        return item.UserData == data ? item : item with { UserData = data };
    }

    internal ImmutableArray<MediaItem> Apply(ImmutableArray<MediaItem> items)
    {
        ImmutableArray<MediaItem>.Builder? changed = null;
        for (var i = 0; i < items.Length; i++)
        {
            var updated = Apply(items[i]);
            if (!ReferenceEquals(updated, items[i])) (changed ??= items.ToBuilder())[i] = updated;
        }
        return changed?.MoveToImmutable() ?? items;
    }

    internal QueryPage<MediaItem> Apply(QueryPage<MediaItem> page)
    {
        var updated = Apply(page.Items);
        return updated == page.Items ? page : page with { Items = updated, Original = page.Original ?? page };
    }
}
