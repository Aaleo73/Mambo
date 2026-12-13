using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Mambo.App.Shell;
using Mambo.Core.Contracts;
using Microsoft.UI.Xaml;

namespace Mambo.App.ViewModels;

/// <summary>详情观察与选季、选集状态；所有查询只依赖前后端契约。</summary>
public sealed partial class DetailViewModel : ObservableObject, IDisposable
{
    private readonly ILibraryService library;
    private readonly PlaybackLauncher launcher;
    private readonly IPlaybackService playback;
    private readonly HeroSlideViewModel? heroPreview;
    private readonly CancellationTokenSource scope = new();
    private readonly IQuery<MediaItem> detail = null!;
    private IQuery<MediaItem>? seriesDetail;
    private IQuery<MediaItem>? versionDetail;
    private string? versionTarget;
    private string? versionKey;
    private IQuery<MediaItem>? nextUp;
    private IQuery<ImmutableArray<SeasonInfo>>? seasons;
    private IPagedQuery<MediaItem>? episodes;
    private ImmutableArray<MediaItem> displayedEpisodes;
    private MediaItem? item;
    private MediaItem? selectedEpisode;
    private string? seriesId;
    private string? selectedSeasonId;
    private string? preferredEpisodeId;
    private string? preferredSeasonId;
    private string? notifiedEpisodeId;
    private bool manualSeason;
    private bool manualEpisode;
    private bool locatingEpisode;
    private bool disposed;
    private int episodeGeneration;

    public DetailViewModel(ILibraryService library, PlaybackLauncher launcher, IPlaybackService playback, string itemId,
        HeroSlideViewModel? heroPreview = null)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(playback);
        ArgumentException.ThrowIfNullOrEmpty(itemId);
        this.library = library;
        this.launcher = launcher;
        this.playback = playback;
        this.heroPreview = heroPreview;
        try
        {
            detail = library.ObserveDetail(itemId, scope.Token);
            detail.Updated += OnDetailUpdated;
            playback.Changed += OnStartingChanged;
            ApplyDetail();
        }
        catch
        {
            FailedConstruction.Release(scope.Cancel, () => playback.Changed -= OnStartingChanged,
                () => { if (detail is not null) detail.Updated -= OnDetailUpdated; },
                () => detail?.Dispose(),
                () => { if (seriesDetail is not null) seriesDetail.Updated -= OnSeriesUpdated; }, () => seriesDetail?.Dispose(),
                () => { if (nextUp is not null) nextUp.Updated -= OnSeriesUpdated; }, () => nextUp?.Dispose(),
                () => { if (seasons is not null) seasons.Updated -= OnSeriesUpdated; }, () => seasons?.Dispose(),
                () => { if (episodes is not null) episodes.Updated -= OnEpisodesUpdated; }, () => episodes?.Dispose(), scope.Dispose);
            throw;
        }
    }

    public ObservableCollection<DetailSeasonViewModel> Seasons { get; } = [];
    public ObservableCollection<DetailEpisodeViewModel> Episodes { get; } = [];
    public ObservableCollection<DetailPersonViewModel> People { get; } = [];
    public event EventHandler? TargetEpisodeAvailable;

    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial bool HasError { get; private set; }
    [ObservableProperty] public partial bool HasContent { get; private set; }
    [ObservableProperty] public partial bool HasRefreshError { get; private set; }
    [ObservableProperty] public partial string ErrorText { get; private set; } = "";
    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string Overview { get; private set; } = "";
    /// <summary>hero 上的评分信息；页面按原版的样式逐项排出来。</summary>
    [ObservableProperty] public partial HeroMetaInfo Meta { get; private set; } = new("", "", "", "");
    [ObservableProperty] public partial string EpisodeLine { get; private set; } = "";
    [ObservableProperty] public partial string PlayLabel { get; private set; } = "播放";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPlayHint))] public partial string PlayHint { get; private set; } = "";
    /// <summary>时长提示那块底只在有字时显示。</summary>
    public bool HasPlayHint => PlayHint.Length > 0;
    [ObservableProperty] public partial string PlayItemId { get; private set; } = "";
    [ObservableProperty] public partial object? Backdrop { get; private set; }
    [ObservableProperty] public partial object? Logo { get; private set; }
    [ObservableProperty] public partial bool ShowEpisodeSection { get; private set; }
    [ObservableProperty] public partial bool IsSeriesLoading { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPeopleSection))] public partial bool IsPeopleLoading { get; private set; }
    [ObservableProperty] public partial string SeriesErrorText { get; private set; } = "";
    [ObservableProperty] public partial bool HasSeriesError { get; private set; }
    [ObservableProperty] public partial bool IsEpisodesLoading { get; private set; }
    [ObservableProperty] public partial bool IsLoadingMore { get; private set; }
    [ObservableProperty] public partial bool HasEpisodesError { get; private set; }
    [ObservableProperty] public partial bool HasEpisodeMoreError { get; private set; }
    [ObservableProperty] public partial bool IsEpisodesEmpty { get; private set; }
    [ObservableProperty] public partial string EpisodeErrorText { get; private set; } = "";
    [ObservableProperty] public partial double ProgressFraction { get; private set; }
    [ObservableProperty] public partial bool IsStarting { get; private set; }

    public bool HasLogo => Logo is not null;
    public bool HasTitle => Logo is null;
    public bool HasEpisodeLine => EpisodeLine.Length > 0;
    public bool HasContextLine => HasEpisodeLine || HasPlayHint;
    public bool HasContextDot => HasEpisodeLine && HasPlayHint;
    public bool HasPeople => People.Count > 0;
    public bool ShowPeopleSection => HasPeople || IsPeopleLoading;
    public bool HasProgress => ProgressFraction > 0;
    public bool CanPlay => !IsStarting && PlayItemId.Length > 0;
    public bool CanReplay => CanPlay && ProgressFraction > 0;
    public ImmutableArray<PlaybackVersion> Versions { get; private set; } = [];
    public bool HasVersions => Versions.Length > 1 || versionKey is not null;
    public string? VersionKey => versionKey;
    public string VersionLabel
    {
        get
        {
            for (var index = 0; index < Versions.Length; index++)
                if (Versions[index].Key == versionKey) return $"版本 {index + 1}";
            return versionKey is null ? "版本" : "版本待确认";
        }
    }
    public string? SelectedEpisodeId => selectedEpisode?.Id;
    public string? SelectedSeasonId => selectedSeasonId;
    public bool HasMoreEpisodes => episodes?.HasMore ?? false;

    public async Task PlayAsync(bool fromBeginning = false)
    {
        if (disposed || !CanPlay) return;
        await launcher.PlayAsync(PlayItemId, fromBeginning ? 0 : null, BuildLaunchHint(PlayItemId), versionKey);
    }

    public Task PlayEpisodeAsync(string itemId) => !disposed && Episodes.Any(episode => episode.Id == itemId)
        ? launcher.PlayAsync(itemId, null, BuildLaunchHint(itemId), itemId == versionTarget ? versionKey : null)
        : Task.CompletedTask;

    public void SelectVersion(string target, string? key)
    {
        if (disposed || target != versionTarget || (key is not null && !Versions.Any(v => v.Key == key))) return;
        versionKey = key;
        OnPropertyChanged(nameof(HasVersions));
        OnPropertyChanged(nameof(VersionLabel));
    }

    private void ObserveVersions(string target)
    {
        if (target != versionTarget)
        {
            ReleaseVersions();
            versionTarget = target;
            versionKey = null;
            // 分集列表保持精简，只观察详情主按钮指向的单集。选源资料不阻塞默认播放。
            if (target.Length > 0 && target != item?.Id)
            {
                versionDetail = library.ObserveDetail(target, scope.Token);
                versionDetail.Updated += OnVersionsUpdated;
            }
        }
        OnVersionsUpdated(null, EventArgs.Empty);
    }

    private void OnVersionsUpdated(object? sender, EventArgs args)
    {
        if (disposed || sender is not null && sender != versionDetail) return;
        var source = versionTarget == item?.Id ? item : versionDetail?.Current;
        Versions = source is not null && source.Id == versionTarget ? source.Versions : [];
        // 同一目标的增量刷新可能不含媒体源。保留明确选择，开播时以 PlaybackInfo 为准。
        OnPropertyChanged(nameof(HasVersions));
        OnPropertyChanged(nameof(VersionLabel));
    }

    private void ReleaseVersions()
    {
        if (versionDetail is null) return;
        versionDetail.Updated -= OnVersionsUpdated;
        versionDetail.Dispose();
        versionDetail = null;
    }

    private PlaybackLaunchHint BuildLaunchHint(string targetId)
    {
        var seriesName = seriesDetail?.Current?.Name
            ?? (item?.Kind == MediaKind.Series ? item.Name : item?.SeriesName)
            ?? (heroPreview?.SeriesId is { Length: > 0 } ? heroPreview.Title : null);
        var isEpisodic = ShowEpisodeSection
            || item?.Kind is MediaKind.Series or MediaKind.Season or MediaKind.Episode
            || !string.IsNullOrEmpty(item?.SeriesId);
        var matched = Episodes.FirstOrDefault(ep => ep.Id == targetId)?.Item;
        if (isEpisodic && Episodes.Count > 1 && matched is not null)
        {
            ImmutableArray<PlaybackEntry> entries = [.. Episodes.Select(ep => PlaybackLaunchHint.FromMediaItem(ep.Item, seriesName))];
            return new PlaybackLaunchHint(targetId, true, entries.FirstOrDefault(ep => ep.ItemId == targetId), entries);
        }
        var target = matched ?? (selectedEpisode?.Id == targetId ? selectedEpisode
            : nextUp?.Current is { } next && next.Id == targetId ? next : item);
        return new PlaybackLaunchHint(targetId, isEpisodic,
            target is null ? null : PlaybackLaunchHint.FromMediaItem(target, seriesName));
    }

    public void SelectEpisode(string itemId)
    {
        if (selectedEpisode?.Id == itemId)
        {
            ClearEpisodeSelection();
            return;
        }
        var target = Episodes.FirstOrDefault(e => e.Id == itemId)?.Item;
        if (target is null) return;
        manualEpisode = true;
        preferredEpisodeId = target.Id;
        selectedEpisode = target;
        ApplyHero();
        ApplyEpisodeSelection();
    }

    public void ClearEpisodeSelection()
    {
        if (selectedEpisode is null && preferredEpisodeId is null) return;
        manualEpisode = true;
        preferredEpisodeId = null;
        selectedEpisode = null;
        ApplyEpisodeSelection();
        ApplyHero();
    }

    public void SelectSeason(string seasonId)
    {
        if (!Seasons.Any(s => s.Id == seasonId)) return;
        manualSeason = true;
        manualEpisode = false;
        preferredEpisodeId = null;
        selectedEpisode = null;
        if (selectedSeasonId == seasonId)
        {
            ApplyEpisodeSelection();
            ApplyHero();
            return;
        }
        ChangeSeason(seasonId);
    }

    public void RestoreSelection(string? seasonId, string? episodeId)
    {
        preferredSeasonId = seasonId;
        preferredEpisodeId = episodeId;
        manualSeason = seasonId is not null;
        manualEpisode = episodeId is not null;
        ApplySeries();
    }

    public async Task RefreshAsync()
    {
        var work = new List<Task> { detail.RefreshAsync(scope.Token) };
        if (versionDetail is not null) work.Add(versionDetail.RefreshAsync(scope.Token));
        if (seriesDetail is not null) work.Add(seriesDetail.RefreshAsync(scope.Token));
        if (nextUp is not null) work.Add(nextUp.RefreshAsync(scope.Token));
        if (seasons is not null) work.Add(seasons.RefreshAsync(scope.Token));
        if (episodes is not null) work.Add(episodes.RefreshAsync(scope.Token));
        try { await Task.WhenAll(work); }
        catch (OperationCanceledException) { }
    }

    public async Task LoadMoreAsync()
    {
        var query = episodes;
        if (query is null || query.IsLoading || !query.HasMore) return;
        try { await query.LoadMoreAsync(scope.Token); }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        scope.Cancel();
        playback.Changed -= OnStartingChanged;
        detail.Updated -= OnDetailUpdated;
        detail.Dispose();
        ReleaseVersions();
        DisposeSeries();
        scope.Dispose();
    }

    private void OnDetailUpdated(object? sender, EventArgs e) => ApplyDetail();
    private void OnSeriesUpdated(object? sender, EventArgs e) => ApplySeries();
    private void OnEpisodesUpdated(object? sender, EventArgs e) => ApplyEpisodes();
    private void OnStartingChanged(object? sender, EventArgs e)
    {
        IsStarting = playback.IsStarting;
        OnPropertyChanged(nameof(CanPlay));
        OnPropertyChanged(nameof(CanReplay));
    }

    private void ApplyDetail()
    {
        if (disposed) return;
        IsLoading = !detail.IsInitialized && detail.Error is null;
        HasError = detail.Error is not null && detail.Current is null;
        HasRefreshError = detail.Error is not null && detail.IsInitialized && detail.Current is not null;
        ErrorText = detail.Error?.Message ?? "";
        item = detail.IsInitialized ? detail.Current : null;
        if (item is null)
        {
            if (IsLoading && heroPreview is { } preview)
            {
                // 从首页 Hero 点入时先用已展示的同作品信息占位，并立即并行发起季/集查询，
                // 让底部首帧就呈现与首页对齐的骨架卡片，消除空白与串行等待。
                IsLoading = false;
                Title = preview.Title;
                Overview = preview.Overview;
                Meta = new HeroMetaInfo(preview.RatingText, preview.Year, preview.Genres, preview.OfficialRating);
                Backdrop = preview.Backdrop;
                Logo = preview.Logo;
                HasContent = true;
                if (preview.SeriesId is { Length: > 0 } previewSeriesId)
                {
                    IsPeopleLoading = false;
                    EnsureSeriesObserved(previewSeriesId, preview.Kind, preview.Id);
                    ApplySeries();
                }
                else
                {
                    ShowEpisodeSection = false;
                    IsSeriesLoading = false;
                    IsPeopleLoading = true;
                    if (preview.Kind is MediaKind.Movie or MediaKind.Video) PlayItemId = preview.Id;
                }
                OnPropertyChanged(nameof(HasLogo));
                OnPropertyChanged(nameof(HasTitle));
                OnPropertyChanged(nameof(CanPlay));
                OnPropertyChanged(nameof(CanReplay));
                return;
            }
            DisposeSeries();
            ShowEpisodeSection = false;
            IsSeriesLoading = false;
            IsPeopleLoading = false;
            HasContent = false;
            return;
        }
        IsPeopleLoading = false;
        var wanted = item.Kind == MediaKind.Series ? item.Id : item.SeriesId;
        EnsureSeriesObserved(wanted, item.Kind, item.Id);
        if (selectedEpisode?.Id == item.Id) selectedEpisode = item;
        ApplySeries();
        HasContent = true;
        OnStartingChanged(null, EventArgs.Empty);
    }

    private void EnsureSeriesObserved(string? wanted, MediaKind kind, string entryId)
    {
        if (seriesId == wanted) return;
        DisposeSeries();
        seriesId = wanted;
        if (wanted is null) return;
        if (kind != MediaKind.Series)
        {
            seriesDetail = library.ObserveDetail(wanted, scope.Token);
            seriesDetail.Updated += OnSeriesUpdated;
        }
        nextUp = library.ObserveNextUp(wanted, scope.Token);
        seasons = library.ObserveSeasons(wanted, scope.Token);
        nextUp.Updated += OnSeriesUpdated;
        seasons.Updated += OnSeriesUpdated;
        if (kind == MediaKind.Episode) preferredEpisodeId = entryId;
    }

    private void ApplySeries()
    {
        if (disposed) return;
        ShowEpisodeSection = seriesId is not null;
        IsSeriesLoading = seasons is { IsInitialized: false, Error: null } || nextUp is { IsInitialized: false, Error: null };
        SeriesErrorText = nextUp?.Error is { } upError ? "无法确定接下来播放的剧集：" + upError.Message
            : seasons?.Error is { } seasonError ? "无法加载剧集季：" + seasonError.Message
            : seriesDetail?.Error is { } seriesError ? "剧集信息加载失败：" + seriesError.Message : "";
        HasSeriesError = SeriesErrorText.Length > 0;
        var values = seasons.ItemsOrEmpty();
        if (!values.Select(s => s.Id).SequenceEqual(Seasons.Select(s => s.Id)) ||
            values.Where((s, index) => s != Seasons[index].Season).Any())
        {
            Seasons.Clear();
            foreach (var season in values) Seasons.Add(new DetailSeasonViewModel(season));
        }
        var resumeTarget = item?.Kind == MediaKind.Episode && !manualEpisode ? item : nextUp?.Current;
        // 仅当直接进入单集详情时默认选中该集；进入剧集/季详情保持总览态，展示剧集总简介。
        if (item?.Kind == MediaKind.Episode && !manualEpisode && !manualSeason)
        {
            preferredEpisodeId = item.Id;
            selectedEpisode = item;
        }
        var wanted = preferredSeasonId ?? selectedSeasonId;
        if (!manualSeason && resumeTarget?.SeasonId is { } targetSeason && values.Any(s => s.Id == targetSeason)) wanted = targetSeason;
        else if (!values.Any(s => s.Id == wanted)) wanted = item?.Kind == MediaKind.Season && values.Any(s => s.Id == item.Id)
            ? item.Id : values.FirstOrDefault()?.Id;
        if (values.Length > 0) preferredSeasonId = null;
        if (wanted is not null && selectedSeasonId != wanted)
        {
            ChangeSeason(wanted);
            return;
        }
        foreach (var season in Seasons) season.IsSelected = season.Id == selectedSeasonId;
        ApplyEpisodes();
    }

    private void ChangeSeason(string id)
    {
        episodeGeneration++;
        locatingEpisode = false;
        notifiedEpisodeId = null;
        if (episodes is not null) { episodes.Updated -= OnEpisodesUpdated; episodes.Dispose(); }
        selectedSeasonId = id;
        if (selectedEpisode?.SeasonId != id) selectedEpisode = null;
        Episodes.Clear();
        displayedEpisodes = default;
        episodes = library.ObserveEpisodes(id, 30, scope.Token);
        episodes.Updated += OnEpisodesUpdated;
        foreach (var season in Seasons) season.IsSelected = season.Id == id;
        OnPropertyChanged(nameof(SelectedSeasonId));
        ApplyEpisodes();
    }

    private void ApplyEpisodes()
    {
        if (disposed) return;
        var query = episodes;
        var values = query?.Items ?? [];
        if (values.IsDefault) values = [];
        if (displayedEpisodes != values)
        {
            SyncEpisodes(values);
            displayedEpisodes = values;
        }
        IsEpisodesLoading = query is { IsInitialized: false, Error: null };
        IsLoadingMore = query is { IsInitialized: true, IsLoading: true, IsRefreshing: false };
        HasEpisodesError = query?.Error is not null && Episodes.Count == 0;
        HasEpisodeMoreError = query?.Error is not null && Episodes.Count > 0;
        EpisodeErrorText = query?.Error?.Message ?? "";
        IsEpisodesEmpty = query is { IsInitialized: true, Error: null } && Episodes.Count == 0;
        if (preferredEpisodeId is { } preferred && Episodes.FirstOrDefault(e => e.Id == preferred) is { } loaded)
        {
            selectedEpisode = loaded.Item;
            if (notifiedEpisodeId != loaded.Id)
            {
                notifiedEpisodeId = loaded.Id;
                TargetEpisodeAvailable?.Invoke(this, EventArgs.Empty);
            }
        }
        else if (IsEpisodesEmpty) selectedEpisode = null;
        else if (preferredEpisodeId is not null && query is { IsInitialized: true, HasMore: false, Error: null })
        {
            preferredEpisodeId = null;
            selectedEpisode = null;
        }
        else if (preferredEpisodeId is not null && query is { IsInitialized: true, HasMore: true, IsLoading: false, Error: null } && !locatingEpisode)
            _ = LocateEpisodeAsync(query, episodeGeneration);
        ApplyEpisodeSelection();
        ApplyHero();
        OnPropertyChanged(nameof(HasMoreEpisodes));
    }

    private void SyncEpisodes(ImmutableArray<MediaItem> values)
    {
        var index = 0;
        while (index < Episodes.Count && index < values.Length && Episodes[index].Id == values[index].Id)
        {
            Episodes[index].Update(values[index]);
            index++;
        }
        if (index < Episodes.Count)
        {
            // Remove departed episodes first: deleting one near the start should not move every following card.
            var remainingIds = values.Skip(index).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            for (var i = Episodes.Count - 1; i >= index; i--)
                if (!remainingIds.Contains(Episodes[i].Id)) Episodes.RemoveAt(i);
        }
        for (; index < values.Length; index++)
        {
            var value = values[index];
            var existing = index;
            while (existing < Episodes.Count && Episodes[existing].Id != value.Id) existing++;
            if (existing == Episodes.Count)
            {
                Episodes.Insert(index, new DetailEpisodeViewModel(value));
                continue;
            }
            if (existing != index) Episodes.Move(existing, index);
            Episodes[index].Update(value);
        }
        while (Episodes.Count > values.Length) Episodes.RemoveAt(Episodes.Count - 1);
    }

    private async Task LocateEpisodeAsync(IPagedQuery<MediaItem> query, int generation)
    {
        if (preferredEpisodeId is null) return;
        locatingEpisode = true;
        try
        {
            while (!disposed && generation == episodeGeneration && query.HasMore && query.Error is null &&
                !query.Items.Any(e => e.Id == preferredEpisodeId))
            {
                var count = query.Items.Length;
                await query.LoadMoreAsync(scope.Token);
                if (query.Items.Length <= count) break;
            }
        }
        catch (OperationCanceledException) { }
        finally { if (generation == episodeGeneration) locatingEpisode = false; }
    }

    private void ApplyEpisodeSelection()
    {
        foreach (var episode in Episodes) episode.IsSelected = episode.Id == selectedEpisode?.Id;
    }

    internal static MediaItem? PlaybackTarget(MediaItem entry, MediaItem? selected, string? seasonId)
    {
        if (entry.Kind is MediaKind.Movie or MediaKind.Video) return entry;
        if (selected is not null && (seasonId is null || selected.SeasonId is null || selected.SeasonId == seasonId))
            return selected;
        return entry.Kind == MediaKind.Episode && (seasonId is null || entry.SeasonId == seasonId) ? entry : null;
    }

    private MediaItem? DefaultSeasonPlayTarget()
    {
        if (item is null || item.Kind is MediaKind.Movie or MediaKind.Video) return null;
        if (!manualSeason && nextUp?.Current is { } next &&
            (selectedSeasonId is null || next.SeasonId is null || next.SeasonId == selectedSeasonId))
            return Episodes.FirstOrDefault(e => e.Id == next.Id)?.Item ?? next;
        return Episodes.Count > 0 ? Episodes[0].Item : null;
    }

    private void ApplyHero()
    {
        if (item is null || disposed) return;
        var heading = seriesDetail?.Current ?? item;
        var explicitTarget = PlaybackTarget(item, selectedEpisode, selectedSeasonId);
        var target = explicitTarget ?? DefaultSeasonPlayTarget();
        var showEpisodeDetails = selectedEpisode is not null;
        Title = heading.Kind == MediaKind.Episode && !string.IsNullOrEmpty(heading.SeriesName) ? heading.SeriesName! : heading.Name;
        Backdrop = ImagePicker.First(item, ImageKind.Backdrop) ?? ImagePicker.First(heading, ImageKind.Backdrop, ImageKind.Primary) ?? ImagePicker.First(item, ImageKind.Primary);
        Logo = ImagePicker.First(heading, ImageKind.Logo) ?? ImagePicker.First(item, ImageKind.Logo);
        Overview = showEpisodeDetails && !string.IsNullOrWhiteSpace(explicitTarget?.Overview)
            ? explicitTarget!.Overview!
            : heading.Overview ?? "";
        Meta = new HeroMetaInfo(heading.CommunityRating is > 0 and var rating ? rating.ToString("0.0", CultureInfo.InvariantCulture) : "",
            MediaCardViewModel.Year(heading), string.Join("/", heading.Genres.Take(3)), heading.OfficialRating ?? "");
        PlayItemId = target?.Id ?? "";
        ObserveVersions(PlayItemId);
        ProgressFraction = target is null ? 0 : MediaCardViewModel.Progress(target);
        EpisodeLine = target?.Kind == MediaKind.Episode && (showEpisodeDetails || ProgressFraction > 0)
            ? MediaCardViewModel.JoinParts(target.ParentIndexNumber is { } season ? $"第 {season} 季" : "",
                target.IndexNumber is { } episode ? $"第 {episode} 集" : "", MediaCardViewModel.DistinctEpisodeName(target)) : "";
        PlayLabel = (ProgressFraction > 0 ? "继续播放" : target?.UserData.Played == true ? "重新播放" : "播放") +
            (target?.Kind == MediaKind.Episode && target.IndexNumber is { } number ? $" 第 {number} 集" : "");
        var showDuration = showEpisodeDetails || item.Kind is MediaKind.Movie or MediaKind.Video;
        PlayHint = target is null ? "请选择一集"
            : ProgressFraction > 0 ? MediaCardViewModel.RemainingText(target)
            : showDuration ? Duration(target.RunTimeTicks) : "";
        if (target?.UserData.Played == true && showDuration) PlayHint = MediaCardViewModel.JoinParts("已看完", PlayHint);
        var people = heading.People.IsDefaultOrEmpty ? item.People : heading.People;
        if (!people.Select(p => p.Id).SequenceEqual(People.Select(p => p.Id)) || people.Where((p, index) => p != People[index].Person).Any())
        {
            People.Clear();
            foreach (var person in people) People.Add(new DetailPersonViewModel(person));
        }
        foreach (var property in new[] { nameof(HasLogo), nameof(HasTitle), nameof(HasEpisodeLine), nameof(HasContextLine), nameof(HasContextDot), nameof(HasPeople), nameof(ShowPeopleSection), nameof(HasProgress), nameof(CanPlay), nameof(CanReplay), nameof(SelectedEpisodeId) })
            OnPropertyChanged(property);
    }

    private void DisposeSeries()
    {
        if (seriesDetail is not null) { seriesDetail.Updated -= OnSeriesUpdated; seriesDetail.Dispose(); }
        if (nextUp is not null) { nextUp.Updated -= OnSeriesUpdated; nextUp.Dispose(); }
        if (seasons is not null) { seasons.Updated -= OnSeriesUpdated; seasons.Dispose(); }
        if (episodes is not null) { episodes.Updated -= OnEpisodesUpdated; episodes.Dispose(); }
        seriesId = null;
        seriesDetail = null; nextUp = null; seasons = null; episodes = null;
        selectedSeasonId = null; selectedEpisode = null; preferredEpisodeId = null;
        Seasons.Clear(); Episodes.Clear();
        displayedEpisodes = default;
        episodeGeneration++;
    }

    internal static string Duration(long? ticks) => ticks is > 0 ? $"{Math.Max(1, (int)Math.Round(TimeSpan.FromTicks(ticks.Value).TotalMinutes))} 分钟" : "";
}

/// <summary>评分、年份、类型（用 / 连接）、分级；没有的项为空字符串。</summary>
public sealed record HeroMetaInfo(string Rating, string Year, string Genres, string OfficialRating);

public sealed partial class DetailSeasonViewModel(SeasonInfo season) : ObservableObject
{
    internal SeasonInfo Season { get; } = season;
    public string Id => Season.Id;
    public string Title => Season.IndexNumber is > 0 and var number ? $"第 {number} 季" : Season.Name;
    [ObservableProperty] public partial bool IsSelected { get; internal set; }
}

public sealed partial class DetailEpisodeViewModel(MediaItem item) : ObservableObject
{
    internal MediaItem Item { get; private set; } = item;
    public string Id => Item.Id;
    // 名字只是"第 3 集"这类时不再写成"3. 第3集"，直接显示集号。
    public string Title => Item.IndexNumber is not { } number ? Item.Name
        : MediaCardViewModel.DistinctEpisodeName(Item) is { Length: > 0 } name ? $"{number}. {name}" : $"第 {number} 集";
    public string Subtitle => MediaCardViewModel.JoinParts(Item.PremiereDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", DetailViewModel.Duration(Item.RunTimeTicks));
    public object? Image => ImagePicker.Landscape(Item);
    public bool Played => Item.UserData.Played;
    public bool HasProgress => MediaCardViewModel.Progress(Item) > 0;
    public GridLength ProgressDone => new(Math.Max(MediaCardViewModel.Progress(Item), 0.0001), GridUnitType.Star);
    public GridLength ProgressRest => new(Math.Max(1 - MediaCardViewModel.Progress(Item), 0.0001), GridUnitType.Star);
    [ObservableProperty] public partial bool IsSelected { get; internal set; }

    internal void Update(MediaItem value)
    {
        var previous = Item;
        if (ReferenceEquals(previous, value)) return;
        Item = value;
        if (previous.Name != value.Name || previous.IndexNumber != value.IndexNumber) OnPropertyChanged(nameof(Title));
        if (previous.PremiereDate?.Date != value.PremiereDate?.Date || previous.RunTimeTicks != value.RunTimeTicks) OnPropertyChanged(nameof(Subtitle));
        if ((previous.Kind != value.Kind || previous.Images != value.Images) && !Equals(ImagePicker.Landscape(previous), Image))
            OnPropertyChanged(nameof(Image));
        if (previous.UserData.Played != value.UserData.Played) OnPropertyChanged(nameof(Played));
        var previousProgress = MediaCardViewModel.Progress(previous);
        var progress = MediaCardViewModel.Progress(value);
        if (previousProgress == progress) return;
        if ((previousProgress > 0) != (progress > 0)) OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(ProgressDone));
        OnPropertyChanged(nameof(ProgressRest));
    }
}

public sealed partial class DetailPersonViewModel(PersonInfo person)
{
    internal PersonInfo Person { get; } = person;
    public string Id => Person.Id;
    public string Name => Person.Name;
    public object? Image => Person.Image;
    public bool HasNoImage => Person.Image is null;
    public string Role => !string.IsNullOrWhiteSpace(Person.Role) ? Person.Role : Person.Kind switch
    {
        PersonKind.Director => "导演", PersonKind.Writer => "编剧", PersonKind.Producer => "制片", PersonKind.Actor => "演员", _ => "演职员",
    };
}
