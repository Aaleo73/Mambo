using System.Collections.Immutable;

namespace Mambo.Core.Contracts;

public enum EngineKind
{
    Embedded,
    External,
    Demo,
}

public enum PlayerPhase
{
    Preparing,
    Opening,
    Playing,
    Interstitial,
    Failed,
    Closing,
    Closed,
}

public enum TrackKind
{
    Audio,
    Subtitle,
}

public enum FrameStepDirection
{
    Backward,
    Forward,
}

/// <summary>界面使用的连播数据，不包含片源 URL、认证头或服务器播放会话令牌。</summary>
public sealed record PlaybackEntry(string ItemId, string Title)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? VersionKey { get; internal init; }
    public bool Matches(string itemId, string? versionKey) =>
        ItemId == itemId && (versionKey is null || versionKey == VersionKey);
    public string? SeriesId { get; init; }
    public string? SeriesName { get; init; }
    public string? EpisodeName { get; init; }
    public UserDataState UserData { get; init; } = new();
    public ImageRef? Image { get; init; }
    public string? SeasonId { get; init; }
    public string? EpisodeLabel { get; init; }
    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }
    public long? DurationTicks { get; init; }
    /// <summary>该集或该片的首播年份，没有时为 null。</summary>
    public int? ProductionYear { get; init; }
}

/// <summary>Id 是不透明的命令标识；Label 最长 96 字符。本地字幕可显示用户文件的安全名称，不含目录。</summary>
public sealed record TrackInfo(string Id, TrackKind Kind, string Label)
{
    public string? Language { get; init; }
    public bool IsDefault { get; init; }
    public string? Title { get; init; }
    public string? Codec { get; init; }
    public string? AudioChannels { get; init; }
    public bool IsForced { get; init; }
    public TrackSource Source { get; init; }
    public SubtitleStyleKind SubtitleStyleKind { get; init; } = SubtitleStyleKind.Unknown;

    public bool CanBeSecondarySubtitle => Kind == TrackKind.Subtitle &&
        Codec?.ToLowerInvariant() is "srt" or "subrip" or "webvtt" or "vtt";
}

/// <summary>只属于当前打开的播放条目。副轨使用独立的顶部位置和十分之一秒偏移。</summary>
public sealed record SecondarySubtitle(string TrackId, int TopPercent = 0, int DelayTenths = 0);
public enum SecondarySubtitleAdjustment { MoveUp, MoveDown, ResetPosition, Earlier, Later, ResetDelay }

public sealed record BufferedRange(long StartTicks, long EndTicks);
 
public sealed record PlaybackChapter(long StartTicks, string Name, ImageRef? Image);
public sealed record PlaybackIntro(long StartTicks, long EndTicks);
public sealed record PlaybackThumbnail(long StartTicks, ImageRef Image);

/// <summary>当前条目的时间轴。两组时间点均严格递增；相同位置保留第一项。</summary>
public sealed record PlaybackTimeline
{
    public static PlaybackTimeline Empty { get; } = new([], []);
    public ImmutableArray<PlaybackChapter> Chapters { get; private init; }
    public ImmutableArray<PlaybackThumbnail> Thumbnails { get; private init; }
    public PlaybackIntro? Intro { get; init; }
    public long? CreditsStartTicks { get; init; }

    public long? IntroEndAt(long position, long duration) =>
        Intro is { } intro && position >= intro.StartTicks && position < intro.EndTicks &&
        intro.EndTicks < duration ? intro.EndTicks : null;

    public bool ShouldOfferNext(long position, long duration)
    {
        if (position < 0 || position >= duration) return false;
        // 片尾刚开始时短暂提示。保留最后 20 秒倒计时，不让卡片一直挡住演职员表。
        return duration - position <= 20 * TimeSpan.TicksPerSecond ||
            CreditsStartTicks is { } credits && credits > 0 && position >= credits && position - credits < 8 * TimeSpan.TicksPerSecond;
    }

    public PlaybackTimeline(ImmutableArray<PlaybackChapter> chapters, ImmutableArray<PlaybackThumbnail> thumbnails)
    {
        Chapters = Ordered(chapters, static chapter => chapter.StartTicks);
        Thumbnails = Ordered(thumbnails, static thumbnail => thumbnail.StartTicks);
    }

    // 两份元数据可独立到达。只合并已整理的数组，不在播放状态机上再次排序。
    internal PlaybackTimeline Merge(PlaybackTimeline part) => this == Empty ? part : this with
    {
        Chapters = part.Chapters.IsEmpty ? Chapters : part.Chapters,
        Thumbnails = part.Thumbnails.IsEmpty ? Thumbnails : part.Thumbnails,
        Intro = part.Intro ?? Intro,
        CreditsStartTicks = part.CreditsStartTicks ?? CreditsStartTicks,
    };

    private static ImmutableArray<T> Ordered<T>(ImmutableArray<T> values, Func<T, long> position)
    {
        if (values.IsDefaultOrEmpty) return [];
        long previous = -1;
        foreach (var value in values)
        {
            var ticks = position(value);
            if (ticks <= previous)
                return values.Where(item => position(item) >= 0).DistinctBy(position).OrderBy(position).ToImmutableArray();
            previous = ticks;
        }
        return values;
    }
}

/// <summary>不可变的界面状态；音轨与字幕菜单各最多包含 32 项。</summary>
public sealed record SessionSnapshot
{
    public PlayerPhase Phase { get; init; } = PlayerPhase.Preparing;
    public EngineKind EngineKind { get; init; } = EngineKind.Embedded;
    public PlaybackEntry? Entry { get; init; }
    public ImmutableArray<PlaybackEntry> Entries { get; init; } = [];
    public int CurrentEntryIndex { get; init; } = -1;
    /// <summary>预载跳过不可用的集时，提示、手动下一集和自然连播共用这个目标。</summary>
    public int? AutoAdvanceIndex { get; init; }
    public long PositionTicks { get; init; }
    public long DurationTicks { get; init; }
    public bool IsPaused { get; init; }
    public bool IsBuffering { get; init; }
    public bool IsSeeking { get; init; }
    public bool StopAfterCurrent { get; init; }
    public bool IsSlowOpening { get; init; }
    public double Volume { get; init; } = 100;
    public bool IsMuted { get; init; }
    public double PlaybackRate { get; init; } = 1;
    /// <summary>最近一次成功应用的画质模式；切换过程中保持旧值。</summary>
    public VideoQualityMode VideoQualityMode { get; init; } = VideoQualityMode.Standard;
    public bool IsVideoQualityChanging { get; init; }
    /// <summary>自动恢复画质失败的非致命提示；不影响播放阶段。手动命令失败通过 AppException 返回。</summary>
    public AppError? VideoQualityError { get; init; }
    public ImmutableArray<TrackInfo> AudioTracks { get; init; } = [];
    public ImmutableArray<TrackInfo> SubtitleTracks { get; init; } = [];
    public string? SelectedAudioTrackId { get; init; }
    public string? SelectedSubtitleTrackId { get; init; }
    public SecondarySubtitle? SecondarySubtitle { get; init; }
    /// <summary>同一媒体重新打开也会改变；前端仅原样传回，不构造此值。</summary>
    public long EntryGeneration { get; init; }
    public double SubtitleDelaySeconds { get; init; }
    public SubtitleStyleSettings SubtitleStyle { get; init; } = new();
    public SubtitleStyleKind SubtitleStyleKind { get; init; } = SubtitleStyleKind.None;
    public bool CanAdjustSubtitleDelay { get; init; }
    public bool CanImportSubtitles { get; init; }
    public ImmutableArray<BufferedRange> BufferedRanges { get; init; } = [];
    public PlaybackTimeline Timeline { get; init; } = PlaybackTimeline.Empty;
    public AppError? Error { get; init; }
    public DateTimeOffset CapturedAtUtc { get; init; }
    /// <summary>Demo 会话纯色画面的 ARGB 值，不是原生对象句柄。</summary>
    public uint? DemoColorArgb { get; init; }

    public bool CanPrevious => CurrentEntryIndex > 0;
    internal int NextEntryIndex => AutoAdvanceIndex ?? CurrentEntryIndex + 1;
    public bool CanNext => CurrentEntryIndex >= 0 && NextEntryIndex > CurrentEntryIndex && NextEntryIndex < Entries.Length;
    public PlaybackEntry? NextEntry => CanNext ? Entries[NextEntryIndex] : null;

    /// <summary>按菜单顺序循环。字幕末项之后为关闭，音轨末项之后回到首项。</summary>
    public TrackInfo? NextTrack(TrackKind kind)
    {
        var subtitle = kind == TrackKind.Subtitle;
        var tracks = subtitle ? SubtitleTracks : AudioTracks;
        if (tracks.IsDefaultOrEmpty) return null;
        var selected = subtitle ? SelectedSubtitleTrackId : SelectedAudioTrackId;
        for (var i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].Id != selected) continue;
            if (i + 1 < tracks.Length) return tracks[i + 1];
            return subtitle ? null : tracks[0];
        }
        return tracks[0];
    }
}

/// <summary>仅当前端的替换确认通过后才设置 ReplaceCurrent。</summary>
public sealed record PlayRequest(string ItemId, long? StartTicks = null, bool ReplaceCurrent = false)
{
    /// <summary>仅对 ItemId 对应的条目生效。留空时自动选源。</summary>
    public string? VersionKey { get; init; }
}
