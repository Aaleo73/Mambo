using System.Collections.Immutable;

namespace Mambo.Core.Contracts;

public enum MediaKind
{
    Movie,
    Series,
    Season,
    Episode,
    Video,
}

public enum LibraryKind
{
    Movies,
    TvShows,
    Mixed,
}

public enum ImageKind
{
    Primary,
    Backdrop,
    Thumb,
    Logo,
    Chapter,
    Thumbnail,
}

/// <summary>当前账号作用域内的图片标识，不包含服务器 URL 或令牌。</summary>
public sealed record ImageRef(string ItemId, ImageKind Kind, string? Tag = null, int Index = 0)
{
    public long? PositionTicks { get; init; }
    public string? MediaSourceId { get; init; }

    internal bool HasValidFrameSelector => Kind == ImageKind.Thumbnail
        ? PositionTicks is >= 0 && Index == 0 && (MediaSourceId is null ||
            !string.IsNullOrWhiteSpace(MediaSourceId) && !MediaSourceId.Any(char.IsControl) &&
            System.Text.Encoding.UTF8.GetByteCount(MediaSourceId) <= 256)
        : PositionTicks is null && MediaSourceId is null;
}

public sealed record MediaLibrary(string Id, string Name, LibraryKind Kind);

public sealed record UserDataState(
    long PlaybackPositionTicks = 0,
    bool Played = false,
    int? PlayCount = null,
    DateTimeOffset? LastPlayedUtc = null);

public enum PersonKind
{
    Actor,
    Director,
    Writer,
    Producer,
    Crew,
}

public sealed record PersonInfo(string Id, string Name, PersonKind Kind)
{
    public string? Role { get; init; }
    public ImageRef? Image { get; init; }
}

/// <summary>仅供本次详情页选源的标识和技术规格，不包含文件名或播放地址。</summary>
public sealed record PlaybackVersion(string Key, string Label);

/// <summary>卡片与详情使用的不可变元数据；播放地址与媒体源 DTO 仅保留在后端。</summary>
public sealed record MediaItem(string Id, string Name, MediaKind Kind)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ImmutableArray<PlaybackVersion> Versions { get; init; } = [];
    public string? LibraryId { get; init; }
    public string? SortName { get; init; }
    public string? SeriesId { get; init; }
    public string? SeriesName { get; init; }
    public string? SeasonId { get; init; }
    public int? ParentIndexNumber { get; init; }
    public int? IndexNumber { get; init; }
    public string? Overview { get; init; }
    public int? ProductionYear { get; init; }
    public DateTimeOffset? PremiereDate { get; init; }
    public DateTimeOffset? DateCreatedUtc { get; init; }
    public double? CommunityRating { get; init; }
    public string? OfficialRating { get; init; }
    public long? RunTimeTicks { get; init; }
    public ImmutableArray<string> Genres { get; init; } = [];
    /// <summary>同一 Kind 先自身、再父级与剧集图片；取第一个匹配项并按卡片回退顺序选 Kind。所有数组非 default。</summary>
    public ImmutableArray<ImageRef> Images { get; init; } = [];
    public ImmutableArray<PersonInfo> People { get; init; } = [];
    public UserDataState UserData { get; init; } = new();
}

public sealed record SeasonInfo(string Id, string SeriesId, string Name, int? IndexNumber = null)
{
    public ImageRef? Image { get; init; }
}
