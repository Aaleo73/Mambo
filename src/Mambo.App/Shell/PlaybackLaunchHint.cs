using System.Collections.Immutable;
using Mambo.App.ViewModels;
using Mambo.Core.Contracts;

namespace Mambo.App.Shell;

/// <summary>界面侧开播提示：在后端完成选集规划前提供已知的剧集形态与当季列表，避免播放页进场后才弹出选集栏。</summary>
public sealed record PlaybackLaunchHint(
    string ItemId,
    bool IsEpisodic,
    PlaybackEntry? Entry = null,
    ImmutableArray<PlaybackEntry> PreviewEntries = default)
{
    internal static PlaybackEntry FromMediaItem(MediaItem item, string? fallbackSeriesName = null)
    {
        var seriesName = !string.IsNullOrEmpty(item.SeriesName) ? item.SeriesName : fallbackSeriesName;
        return new PlaybackEntry(item.Id, item.Name)
        {
            SeriesId = item.SeriesId,
            SeriesName = seriesName,
            EpisodeName = item.Kind == MediaKind.Episode ? item.Name : null,
            SeasonId = item.SeasonId,
            SeasonNumber = item.ParentIndexNumber,
            EpisodeNumber = item.IndexNumber,
            EpisodeLabel = item.IndexNumber is null ? null : MediaCardViewModel.EpisodeCode(item),
            DurationTicks = item.RunTimeTicks,
            ProductionYear = item.ProductionYear,
            UserData = item.UserData,
        };
    }

    internal bool Matches(IPlaybackSession session)
    {
        var snapshot = session.Snapshot;
        var currentId = snapshot.Entry?.ItemId;
        if (snapshot.EngineKind != EngineKind.Demo && string.IsNullOrEmpty(currentId)) return true;
        return currentId == ItemId || (!PreviewEntries.IsDefaultOrEmpty && PreviewEntries.Any(entry => entry.ItemId == currentId));
    }
}
