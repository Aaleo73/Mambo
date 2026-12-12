namespace Mambo.Core.Contracts;

/// <summary>在 UI 调度器上通过 IMessenger 发送，让依赖播放进度的读取失效。</summary>
public sealed record PlaybackStopped(string ItemId, string? SeriesId = null, string? SeasonId = null)
{
    // 本地会话结束时上报可能尚未送达。补发确认后会再次通知，届时才可回读服务器进度。
    internal bool IsConfirmed { get; init; } = true;

    // 电影没有父级。剧集元数据不全或补发的旧记录缺失父级时，仍需刷新相应的剧集查询。
    internal bool RefreshMissingParents { get; init; }

    internal PlaybackStopped(PlaybackEntry entry) : this(entry.ItemId, entry.SeriesId, entry.SeasonId)
        => RefreshMissingParents = entry.EpisodeName is not null && (SeriesId is null || SeasonId is null);
}

public sealed record SessionChanged(SessionState State, SessionInfo? Session);

public sealed record SessionExpired;
