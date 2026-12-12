using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Mambo.App.Shell;
using Microsoft.UI.Xaml;
using Mambo.Core.Contracts;

namespace Mambo.App.ViewModels;

/// <summary>播放层的纯契约投影。计时器只插值快照，不向播放引擎轮询。</summary>
public sealed partial class PlayerViewModel : ObservableObject, IDisposable
{
    private readonly IPlaybackSession session;
    private readonly bool episodicHint;
    private readonly PlaybackEntry? previewEntry;
    private readonly string? previewItemId;
    private SessionSnapshot snapshot;
    private long sampleTime;
    private long? seekPreview;
    private long seekHoldUntil;
    private string? entryKey;
    private bool authoritativePlanReceived;
    private long openingSince;
    private bool slowOpeningNotified;
    private bool disposed;

    public PlayerViewModel(IPlaybackSession session, PlaybackLaunchHint? launchHint = null)
    {
        this.session = session;
        episodicHint = launchHint?.IsEpisodic == true;
        previewEntry = launchHint?.Entry;
        previewItemId = launchHint?.ItemId;
        snapshot = session.Snapshot;
        if (!HasAuthoritativePlan(snapshot) && launchHint?.PreviewEntries is { IsDefaultOrEmpty: false, Length: > 1 } preview)
        {
            for (var i = 0; i < preview.Length; i++)
            {
                Episodes.Add(new(preview[i], i)
                {
                    IsCurrent = preview[i].ItemId == launchHint.ItemId,
                    CanSelect = false,
                });
            }
        }
        session.SnapshotChanged += OnSnapshotChanged;
        ApplySnapshot(null);
    }

    internal SessionSnapshot Snapshot => snapshot;
    public ObservableCollection<PlayerEpisodeViewModel> Episodes { get; } = [];
    public bool CanControl => snapshot.Phase == PlayerPhase.Playing;
    public bool CanChangeVideoQuality => CanControl && !IsExternal && !snapshot.IsVideoQualityChanging && !IsVideoQualityCommandPending;
    public VideoQualityMode VideoQualityMode => snapshot.VideoQualityMode;
    public string VideoQualityText => VideoQualityMode switch
    {
        VideoQualityMode.Clear => "清晰",
        VideoQualityMode.Anime => "动画",
        _ => "标准",
    };
    public string VideoQualityAccessibleName => "模式：" + VideoQualityText;
    public bool IsOpening => snapshot.Phase is PlayerPhase.Preparing or PlayerPhase.Opening or PlayerPhase.Interstitial;
    public bool IsFailed => snapshot.Phase == PlayerPhase.Failed;
    public bool IsExternal => snapshot.EngineKind == EngineKind.External;
    public bool IsSlowOpening => IsOpening && (snapshot.IsSlowOpening || openingSince > 0 && Environment.TickCount64 - openingSince >= 20_000);
    public bool IsBuffering => snapshot.IsBuffering && CanControl;
    public bool CanPrevious => CanControl && snapshot.CanPrevious;
    public bool CanNext => CanControl && snapshot.CanNext;
    public bool HasEpisodes => Episodes.Count > 1;
    public bool IsEpisodesPending => !authoritativePlanReceived && episodicHint && Episodes.Count <= 1 && !IsFailed;
    public bool ShowEpisodePanelSlot => HasEpisodes || IsEpisodesPending;
    public string EpisodeCountText => Episodes.Count > 0 ? $"{Episodes.Count} 集" : "";
    public string ActiveEpisodeId => authoritativePlanReceived ? snapshot.Entry?.ItemId ?? "" : previewItemId ?? snapshot.Entry?.ItemId ?? "";
    public bool IsPaused => snapshot.IsPaused && CanControl;
    public string PauseGlyph => (string)Application.Current.Resources[snapshot.IsPaused ? "IconPlay" : "IconPause"];
    public string PauseAccessibleName => snapshot.IsPaused ? "继续播放" : "暂停播放";
    public string MuteAccessibleName => snapshot.IsMuted ? "取消静音" : "静音";
    public string VolumeGlyph => (string)Application.Current.Resources[snapshot.IsMuted || snapshot.Volume == 0 ? "IconVolumeMuted" : "IconVolumeWaves"];
    public string RateAccessibleName => "播放速度：" + snapshot.PlaybackRate.ToString("0.##", CultureInfo.InvariantCulture) + "×";
    public string RateToolTip => PlayerShortcuts.ToolTip(PlayerAction.Slower, RateAccessibleName, PlayerAction.Faster);
    public string DurationText => FormatTicks(snapshot.DurationTicks);
    public double DurationSeconds => Math.Max(1, TimeSpan.FromTicks(Math.Max(0, snapshot.DurationTicks)).TotalSeconds);
    public double Volume => Math.Clamp(snapshot.Volume, 0, 100);
    public string VolumeText => Math.Round(Volume).ToString("0", CultureInfo.InvariantCulture);
    public string ErrorText => snapshot.Error?.Message ?? "这部片子暂时打不开";
    private PlaybackEntry? DisplayEntry => authoritativePlanReceived || snapshot.Entry is { Title: not "正在准备播放" }
        ? snapshot.Entry
        : previewEntry ?? snapshot.Entry;
    public string Title => DisplayEntry is { SeriesName: { Length: > 0 } seriesName } ? seriesName : DisplayEntry?.Title ?? "播放";
    public string Subtitle => DisplayEntry is { } entry && !string.IsNullOrEmpty(entry.SeriesName)
        ? $"第 {entry.SeasonNumber?.ToString(CultureInfo.InvariantCulture) ?? "?"} 季 · 第 {entry.EpisodeNumber?.ToString(CultureInfo.InvariantCulture) ?? "?"} 集 · {entry.EpisodeName ?? entry.Title}"
        : "";
    public string ShellTitle => string.IsNullOrEmpty(Subtitle) ? Title : Title + " · " + (DisplayEntry?.EpisodeLabel ?? Subtitle);
    public string NextTitle => snapshot.NextEntry?.Title ?? "";
    public string RemainingText => FormatTicks(Math.Max(0, snapshot.DurationTicks - DisplayPositionTicks));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionSeconds))]
    public partial long DisplayPositionTicks { get; private set; }

    public string PositionText => FormatTicks(DisplayPositionTicks);
    public double PositionSeconds => TimeSpan.FromTicks(DisplayPositionTicks).TotalSeconds;

    [ObservableProperty]
    public partial bool ShowUpNext { get; private set; }

    [ObservableProperty]
    public partial bool ShowSkipIntro { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeVideoQuality))]
    public partial bool IsVideoQualityCommandPending { get; set; }

    public void Tick() => Tick(snapshot.DurationTicks);

    private void Tick(long previousDuration)
    {
        if (disposed) return;
        if (IsSlowOpening != slowOpeningNotified)
        {
            slowOpeningNotified = IsSlowOpening;
            OnPropertyChanged(nameof(IsSlowOpening));
        }
        if (seekPreview is not null && seekHoldUntil > 0 && Environment.TickCount64 > seekHoldUntil)
        {
            seekPreview = null;
            seekHoldUntil = 0;
        }
        var ticks = seekPreview ?? snapshot.PositionTicks;
        if (seekPreview is null && CanControl && !snapshot.IsPaused && !snapshot.IsBuffering && !snapshot.IsSeeking)
        {
            var elapsed = Math.Max(0, Environment.TickCount64 - sampleTime);
            ticks += (long)(elapsed * TimeSpan.TicksPerMillisecond * snapshot.PlaybackRate);
        }
        var before = DisplayPositionTicks;
        DisplayPositionTicks = ClampPosition(ticks);
        const long second = TimeSpan.TicksPerSecond;
        if (before / second != DisplayPositionTicks / second) OnPropertyChanged(nameof(PositionText));
        if (Math.Max(0, previousDuration - before) / second != Math.Max(0, snapshot.DurationTicks - DisplayPositionTicks) / second)
            OnPropertyChanged(nameof(RemainingText));
        var ready = CanControl && !IsExternal && !snapshot.IsSeeking && seekPreview is null;
        ShowUpNext = ready && !snapshot.StopAfterCurrent && snapshot.CanNext &&
            snapshot.Timeline.ShouldOfferNext(DisplayPositionTicks, snapshot.DurationTicks);
        ShowSkipIntro = ready && !ShowUpNext && snapshot.Timeline.IntroEndAt(snapshot.PositionTicks, snapshot.DurationTicks) is not null &&
            snapshot.Timeline.IntroEndAt(DisplayPositionTicks, snapshot.DurationTicks) is not null;
    }

    public long ClampPosition(long ticks) => snapshot.DurationTicks > 0 ? Math.Clamp(ticks, 0, snapshot.DurationTicks) : Math.Max(0, ticks);

    public void PreviewSeek(double seconds)
    {
        if (disposed) return;
        seekPreview = ClampPosition((long)(Math.Max(0, seconds) * TimeSpan.TicksPerSecond));
        seekHoldUntil = 0;
        Tick();
    }

    public void CommitSeekPreview() { if (!disposed) seekHoldUntil = Environment.TickCount64 + 1200; }
    public void CancelSeekPreview()
    {
        if (disposed) return;
        seekPreview = null;
        seekHoldUntil = 0;
        Tick();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        session.SnapshotChanged -= OnSnapshotChanged;
    }

    private void OnSnapshotChanged(object? sender, EventArgs e)
    {
        if (disposed) return;
        var previous = snapshot;
        snapshot = session.Snapshot;
        ApplySnapshot(previous);
    }

    private void ApplySnapshot(SessionSnapshot? previous)
    {
        var now = Environment.TickCount64;
        var publicationDelay = snapshot.CapturedAtUtc == default ? 0 : Math.Clamp((DateTimeOffset.UtcNow - snapshot.CapturedAtUtc).TotalMilliseconds, 0, 2000);
        sampleTime = now - (long)publicationDelay;
        if (IsOpening) { if (openingSince == 0) openingSince = now; }
        else openingSince = 0;
        var changedEntry = entryKey != snapshot.Entry?.ItemId || previous?.EntryGeneration != snapshot.EntryGeneration;
        if (changedEntry)
        {
            entryKey = snapshot.Entry?.ItemId;
            seekPreview = null;
            seekHoldUntil = 0;
        }
        if (seekHoldUntil > 0 && !snapshot.IsSeeking && seekPreview is { } position && Math.Abs(snapshot.PositionTicks - position) < TimeSpan.TicksPerSecond)
        {
            seekPreview = null;
            seekHoldUntil = 0;
        }
        var authoritative = HasAuthoritativePlan(snapshot);
        var planChanged = previous is null || previous.Entries != snapshot.Entries || authoritative != HasAuthoritativePlan(previous);
        var phaseChanged = previous?.Phase != snapshot.Phase;
        if (authoritative && planChanged)
        {
            authoritativePlanReceived = true;
            Episodes.Clear();
            for (var i = 0; i < snapshot.Entries.Length; i++)
                Episodes.Add(new(snapshot.Entries[i], i));
        }
        if (planChanged || phaseChanged || changedEntry || previous?.CurrentEntryIndex != snapshot.CurrentEntryIndex)
        {
            var current = ActiveEpisodeId;
            foreach (var episode in Episodes)
            {
                episode.IsCurrent = episode.ItemId == current;
                episode.CanSelect = authoritative && CanControl;
            }
        }
        if (previous is not null) NotifyChanges(previous, phaseChanged, planChanged);
        Tick(previous?.DurationTicks ?? snapshot.DurationTicks);
    }

    private void NotifyChanges(SessionSnapshot old, bool phaseChanged, bool planChanged)
    {
        OnPropertyChanged(nameof(Snapshot));
        if (phaseChanged)
            Notify(nameof(CanControl), nameof(IsOpening), nameof(IsFailed));
        if (old.EngineKind != snapshot.EngineKind) OnPropertyChanged(nameof(IsExternal));
        if (phaseChanged || old.EngineKind != snapshot.EngineKind || old.IsVideoQualityChanging != snapshot.IsVideoQualityChanging)
            OnPropertyChanged(nameof(CanChangeVideoQuality));
        if (old.VideoQualityMode != snapshot.VideoQualityMode)
            Notify(nameof(VideoQualityMode), nameof(VideoQualityText), nameof(VideoQualityAccessibleName));
        if (phaseChanged || old.IsBuffering != snapshot.IsBuffering) OnPropertyChanged(nameof(IsBuffering));
        if (phaseChanged || old.IsPaused != snapshot.IsPaused)
            Notify(nameof(IsPaused), nameof(PauseGlyph), nameof(PauseAccessibleName));
        if (old.Volume != snapshot.Volume)
            Notify(nameof(Volume), nameof(VolumeText));
        if (old.IsMuted != snapshot.IsMuted) OnPropertyChanged(nameof(MuteAccessibleName));
        if (old.IsMuted != snapshot.IsMuted || old.Volume != snapshot.Volume) OnPropertyChanged(nameof(VolumeGlyph));
        if (old.PlaybackRate != snapshot.PlaybackRate)
            Notify(nameof(RateAccessibleName), nameof(RateToolTip));
        if (old.DurationTicks != snapshot.DurationTicks)
            Notify(nameof(DurationText), nameof(DurationSeconds));
        if (old.Error != snapshot.Error) OnPropertyChanged(nameof(ErrorText));
        if (planChanged || old.Entry != snapshot.Entry)
            Notify(nameof(Title), nameof(Subtitle), nameof(ShellTitle));
        if (planChanged || phaseChanged)
            Notify(nameof(HasEpisodes), nameof(IsEpisodesPending), nameof(ShowEpisodePanelSlot), nameof(EpisodeCountText));
        if (phaseChanged || planChanged || old.CurrentEntryIndex != snapshot.CurrentEntryIndex ||
            old.AutoAdvanceIndex != snapshot.AutoAdvanceIndex)
            Notify(nameof(CanPrevious), nameof(CanNext), nameof(NextTitle));
    }

    private void Notify(params ReadOnlySpan<string> properties)
    {
        foreach (var property in properties) OnPropertyChanged(property);
    }

    private static bool HasAuthoritativePlan(SessionSnapshot value) =>
        value.Entries.Length > 1 ||
        (value.Entries.Length == 1 && (value.Phase != PlayerPhase.Preparing || value.Entry?.Title != "正在准备播放"));

    public static string FormatTicks(long ticks)
    {
        var time = TimeSpan.FromTicks(Math.Max(0, ticks));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }
}

public sealed partial class PlayerEpisodeViewModel : ObservableObject
{
    public PlayerEpisodeViewModel(PlaybackEntry entry, int index)
    {
        ItemId = entry.ItemId;
        Title = entry.EpisodeName ?? entry.Title;
        var number = GetEpisodeNumber(entry, index);
        Number = number.ToString(CultureInfo.InvariantCulture);
        PaddedNumber = number < 100 ? number.ToString("00", CultureInfo.InvariantCulture) : Number;
    }
    public string ItemId { get; }
    public string Title { get; }
    public string Number { get; }
    public string PaddedNumber { get; }
    public string AccessibleName => $"第 {Number} 集，{Title}" + (IsCurrent ? "，正在播放" : "");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName), nameof(HighlightOpacity))]
    public partial bool IsCurrent { get; set; }
    public double HighlightOpacity => IsCurrent ? 1 : 0;
    [ObservableProperty]
    public partial bool CanSelect { get; set; }

    private static int GetEpisodeNumber(PlaybackEntry entry, int index)
    {
        if (entry.EpisodeNumber is { } number) return number;
        var label = entry.EpisodeLabel ?? "";
        var end = label.Length;
        while (end > 0 && !char.IsAsciiDigit(label[end - 1])) end--;
        var start = end;
        while (start > 0 && char.IsAsciiDigit(label[start - 1])) start--;
        if (start < end && int.TryParse(label.AsSpan(start, end - start), CultureInfo.InvariantCulture, out number)) return number;
        var title = entry.Title;
        for (var i = 0; i + 1 < title.Length; i++)
        {
            if ((title[i] is 'E' or 'e') && (title[..i].Contains('S') || title[..i].Contains('s')))
            {
                end = i + 1;
                while (end < title.Length && char.IsAsciiDigit(title[end])) end++;
                if (int.TryParse(title.AsSpan(i + 1, end - i - 1), CultureInfo.InvariantCulture, out number)) return number;
            }
        }
        return index + 1;
    }
}
