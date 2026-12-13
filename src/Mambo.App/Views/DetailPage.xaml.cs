using System.ComponentModel;
using System.Numerics;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Mambo.App.Views.Controls;
using Mambo.Core.Contracts;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace Mambo.App.Views;

public sealed partial class DetailPage : UserControl, INavigablePage, IHeroTransitionPage, IMotionParticipant, IDisposable
{
    // 进度环：直径 26、线宽 2.4。虚线长度以线宽为单位，一整圈是 π × (26 − 2.4) ÷ 2.4。
    private const double RingDashUnits = Math.PI * (26 - 2.4) / 2.4;
    private static readonly ScrollingScrollOptions Instant = new(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore);
    private static readonly ScrollingScrollOptions Animated = new(ScrollingAnimationMode.Enabled, ScrollingSnapPointsMode.Ignore);
    private readonly WindowContext window;
    private readonly BrowseTransitionCoordinator transitions;
    private WindowMotionObserver? motionObserver;
    private WindowContrastObserver? contrastObserver;
    private XamlRoot? observedRoot;
    private readonly RailScroller episodeRail;
    private readonly RailScroller peopleRail;
    private readonly SmoothWheelScroller wheelScroller;
    private bool active;
    private NavEntry? owner;
    private bool disposed;
    private Microsoft.UI.Composition.CompositionPropertySet? scrollProperties;
    private DetailViewState? pendingRestore;
    private IDisposable? scrollRestore;
    private CancellationTokenSource? backdropLoading;
    private CancellationTokenSource? episodePositioning;
    private CompositionScopedBatch? contentBatch;
    private CompositionScopedBatch? playWidthBatch;
    private CompositionGeometricClip? playWidthClip;
    private CompositionRoundedRectangleGeometry? playWidthGeometry;
    private int backdropGeneration;
    private int contentGeneration;
    private int playWidthGeneration;
    private int selectionGeneration;
    private double lastPlayWidth;
    private bool playWidthAnimating;
    private bool backdropRequested;
    private ImageRef? requestedBackdrop;
    private int requestedDecodeWidth;
    private bool contentPresented;
    private bool animateEpisodePosition;
    private string? positionedSeason;
    private string? positionedEpisode;
    private bool highContrast;
    private bool logoReady;
    private bool overviewExpanded;
    private bool episodeTrackWasLoading;
    private bool peopleTrackWasLoading;
    private bool seasonWasLoading;

    public DetailPage(DetailViewModel viewModel, WindowContext window, BrowseTransitionCoordinator transitions)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(transitions);
        this.window = window;
        this.transitions = transitions;
        ViewModel = viewModel;
        InitializeComponent();
        ElementCompositionPreview.SetIsTranslationEnabled(Copy, true);
        ElementCompositionPreview.SetIsTranslationEnabled(Actions, true);
        ElementCompositionPreview.SetIsTranslationEnabled(BodyContent, true);
        ElementCompositionPreview.SetIsTranslationEnabled(ReplayButton, true);
        ElementCompositionPreview.SetIsTranslationEnabled(VersionButton, true);
        contentPresented = ViewModel.HasContent;
        episodeRail = new RailScroller(EpisodeScroller, () => EpisodeScroller.HorizontalOffset, () => EpisodeScroller.ScrollableWidth, () => EpisodeScroller.ViewportWidth,
            (offset, animate) => EpisodeScroller.ScrollTo(offset, 0, animate && Motion.AnimationsEnabled ? Animated : Instant))
        {
            Pitch = (double)Application.Current.Resources["LandscapeWidth"] + (double)Application.Current.Resources["RailSpacing"],
            IsWheelEnabled = false,
        };
        peopleRail = new RailScroller(PeopleScroller, () => PeopleScroller.HorizontalOffset, () => PeopleScroller.ScrollableWidth, () => PeopleScroller.ViewportWidth,
            (offset, animate) => PeopleScroller.ScrollTo(offset, 0, animate && Motion.AnimationsEnabled ? Animated : Instant))
        {
            Pitch = (double)Application.Current.Resources["PersonCardWidth"] + 18,
            IsWheelEnabled = false,
        };
        // 原版的文字阴影：标题 0 2px 10px .65，评分信息 0 1px 3px .65，其余 0 1px 4px .6。
        SoftShadow.AttachDrop(TitleShadow, Heading, HeroArt.TitleShadowBlur, 2, HeroArt.TitleShadowOpacity);
        SoftShadow.AttachDrop(MetaShadow, MetaRow, HeroArt.TextShadowBlur, 1, HeroArt.TextShadowOpacity);
        SoftShadow.AttachDrop(EpisodeShadow, EpisodeText, HeroArt.TextShadowBlur, 1, HeroArt.TextShadowOpacity);
        SoftShadow.AttachDrop(HintShadow, PlayHintText, HeroArt.TextShadowBlur, 1, HeroArt.TextShadowOpacity);
        SoftShadow.AttachDrop(OverviewShadow, OverviewText, HeroArt.TextShadowBlur, 1, HeroArt.TextShadowOpacity);
        ViewModel.TargetEpisodeAvailable += OnTargetEpisodeAvailable;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        Hero.SizeChanged += OnHeroSizeChanged;
        PlayButton.SizeChanged += OnPlayButtonSizeChanged;
        wheelScroller = new SmoothWheelScroller(Scroller);
        ApplyMeta();
        ApplyEpisodeTrack(animateReveal: false);
        ApplyPeopleTrack(animateReveal: false);
        ApplyProgress();
    }

    public DetailViewModel ViewModel { get; }

    /// <summary>圆钮里的进度环当前是否可见，以及它画出的比例。</summary>
    internal bool PlayProgressVisible => PlayProgress.Visibility == Visibility.Visible && PlayProgress.IsLoaded && PlayProgress.ActualWidth > 0;
    internal double ShownPlayProgress { get; private set; }
    internal RailScroller EpisodeRailInteraction => episodeRail;
    internal RailScroller PeopleRailInteraction => peopleRail;

    public void OnNavigatedTo(NavEntry entry, NavigationMode mode, bool created)
    {
        ArgumentNullException.ThrowIfNull(entry);
        active = true;
        owner = entry;
        animateEpisodePosition = false;
        if (!created || entry.ViewState is DetailViewState) contentPresented = true;
        wheelScroller.Stop();
        CancelBackdrop();
        if (created && entry.ViewState is DetailViewState saved)
        {
            pendingRestore = saved;
            RestoreSelection();
            scrollRestore?.Dispose();
            scrollRestore = ScrollState.Restore(Scroller, entry.VerticalOffset);
        }
        if (IsLoaded)
        {
            episodeRail.Attach();
            UpdateBackdropGeometry();
            _ = LoadBackdropAsync();
            RequestEpisodePosition();
            AttachPeopleScroller();
            ApplyStarting();
        }
    }

    public void OnNavigatedFrom(NavEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        entry.VerticalOffset = Scroller.VerticalOffset;
        entry.ViewState = new DetailViewState(ViewModel.SelectedSeasonId, ViewModel.SelectedEpisodeId);
        active = false;
        owner = null;
        scrollRestore?.Dispose();
        scrollRestore = null;
        wheelScroller.Stop();
        CancelBackdrop();
        CancelEpisodePosition();
        SettleMotion();
        DetachScrollers();
    }

    public void Refresh() => _ = ViewModel.RefreshAsync();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        active = false;
        owner = null;
        SettleMotion();
        wheelScroller.Stop();
        CancelBackdrop();
        CancelEpisodePosition();
        scrollRestore?.Dispose();
        scrollRestore = null;
        contrastObserver?.Dispose();
        contrastObserver = null;
        motionObserver?.Dispose();
        motionObserver = null;
        window.ActiveChanged -= OnWindowActiveChanged;
        ObserveRoot(null);
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        SizeChanged -= OnSizeChanged;
        Hero.SizeChanged -= OnHeroSizeChanged;
        PlayButton.SizeChanged -= OnPlayButtonSizeChanged;
        wheelScroller.Dispose();
        DetachScrollers();
        episodeRail.Dispose();
        peopleRail?.Dispose();
        ViewModel.TargetEpisodeAvailable -= OnTargetEpisodeAvailable;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.Dispose();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (disposed) return;
        if (active) episodeRail.Attach();
        contrastObserver ??= new WindowContrastObserver(window, DispatcherQueue, ApplyContrast);
        motionObserver ??= new WindowMotionObserver(window, DispatcherQueue, OnMotionChanged);
        window.ActiveChanged -= OnWindowActiveChanged;
        window.ActiveChanged += OnWindowActiveChanged;
        ObserveRoot(XamlRoot);
        ApplyContrast(contrastObserver.HighContrast);
        UpdateHeroHeight();
        RequestEpisodePosition();
        CheckLoadMore();
        UpdateEpisodeArrows();
        AttachPeopleScroller();
        ApplyStarting();
        _ = LoadBackdropAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachScrollers();
        SettleMotion();
        wheelScroller.Stop();
        CancelBackdrop();
        CancelEpisodePosition();
        scrollRestore?.Dispose();
        scrollRestore = null;
        window.ActiveChanged -= OnWindowActiveChanged;
        ObserveRoot(null);
        motionObserver?.Dispose();
        motionObserver = null;
        contrastObserver?.Dispose();
        contrastObserver = null;
    }

    private void ApplyContrast(bool value)
    {
        if (disposed) return;
        var changed = highContrast != value;
        highContrast = value;
        if (highContrast)
        {
            CancelBackdrop();
            SettleMotion();
            logoReady = false;
            LogoArt.Source = null;
            LogoArt.Visibility = Visibility.Collapsed;
            Heading.Visibility = Visibility.Visible;
        }
        else
        {
            LogoArt.Source = ViewModel.Logo;
            LogoArt.Visibility = ViewModel.HasLogo ? Visibility.Visible : Visibility.Collapsed;
            Heading.Visibility = logoReady && ViewModel.HasLogo ? Visibility.Collapsed : Visibility.Visible;
            if (changed) _ = LoadBackdropAsync();
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateHeroHeight();

    private void ObserveRoot(XamlRoot? root)
    {
        if (ReferenceEquals(observedRoot, root)) return;
        if (observedRoot is not null) observedRoot.Changed -= OnRootChanged;
        observedRoot = root;
        if (observedRoot is not null) observedRoot.Changed += OnRootChanged;
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateHeroHeight();

    private void OnHeroSizeChanged(object sender, SizeChangedEventArgs e) => UpdateBackdropGeometry();

    private void UpdateHeroHeight()
    {
        var width = ActualWidth > 0 ? ActualWidth : transitions.Backdrop?.ActualWidth ?? 0;
        if (width <= 0) return;
        var baseHeight = HeroArt.Height(XamlRoot?.Size.Height ?? ActualHeight, width);
        Hero.MinHeight = baseHeight;
        UpdateBackdropGeometry();
        _ = LoadBackdropAsync();
    }

    private void OnScrollViewChanged(ScrollView sender, object args)
    {
        if (scrollProperties is null || sender.State == ScrollingInteractionState.Idle) UpdateBackdropGeometry();
    }

    private void UpdateBackdropGeometry()
    {
        if (!active || !IsLoaded || ActualWidth <= 0 || owner is not { } current) return;
        // 与首页一致：静止时直接按偏移定位，开始滚动后再由合成器跟随 ScrollView，避免首帧绑定未就绪的滚动源闪跳。
        if (Scroller.State == ScrollingInteractionState.Idle || Scroller.ScrollPresenter is null) scrollProperties = null;
        else scrollProperties ??= Scroller.ExpressionAnimationSources;
        var heroHeight = Hero.ActualHeight > 0 ? Hero.ActualHeight : Hero.MinHeight;
        transitions.UpdateBackdropGeometry(current, Scroller.VerticalOffset, ActualWidth, heroHeight + HeroArt.FadeExtent, scrollProperties);
    }

    private void AttachPeopleScroller()
    {
        if (disposed || !active) return;
        peopleRail.Attach();
        UpdatePeopleArrows();
    }

    private void DetachScrollers()
    {
        episodeRail.Detach();
        peopleRail.Detach();
    }

    private void OnEpisodeViewChanged(ScrollView sender, object args) { CheckLoadMore(); UpdateEpisodeArrows(); }
    private void OnEpisodeExtentChanged(ScrollView sender, object args) { CheckLoadMore(); UpdateEpisodeArrows(); }
    private void OnEpisodeScrollerSizeChanged(object sender, SizeChangedEventArgs e) { CheckLoadMore(); UpdateEpisodeArrows(); }
    private void OnPeopleViewChanged(ScrollView sender, object args) => UpdatePeopleArrows();
    private void OnPeopleExtentChanged(ScrollView sender, object args) => UpdatePeopleArrows();
    private void OnPeopleScrollerSizeChanged(object sender, SizeChangedEventArgs e) => UpdatePeopleArrows();
    private void UpdateEpisodeArrows() => episodeRail?.UpdateArrows(EpisodeArrows, EpisodesLeft, EpisodesRight);
    private void UpdatePeopleArrows() => peopleRail?.UpdateArrows(PeopleArrows, PeopleLeft, PeopleRight);

    private void CheckLoadMore()
    {
        if (!active || !IsLoaded || disposed || ViewModel.HasEpisodeMoreError) return;
        if (EpisodeScroller.ScrollableWidth - EpisodeScroller.HorizontalOffset <= EpisodeScroller.ViewportWidth * 1.5) _ = ViewModel.LoadMoreAsync();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (disposed) return;
        if (e.PropertyName == nameof(DetailViewModel.HasContent))
        {
            RestoreSelection();
            PresentContent();
            _ = LoadBackdropAsync();
            RequestEpisodePosition();
        }
        if (e.PropertyName == nameof(DetailViewModel.HasError)) _ = LoadBackdropAsync();
        if (e.PropertyName is nameof(DetailViewModel.IsEpisodesLoading) or nameof(DetailViewModel.IsSeriesLoading) or nameof(DetailViewModel.ShowEpisodeSection))
        {
            ApplyEpisodeTrack(animateReveal: true);
            var generation = selectionGeneration;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!disposed && active && generation == selectionGeneration) RequestEpisodePosition();
            });
        }
        if (e.PropertyName is nameof(DetailViewModel.IsPeopleLoading) or nameof(DetailViewModel.HasPeople) or nameof(DetailViewModel.ShowPeopleSection))
            ApplyPeopleTrack(animateReveal: true);
        if (e.PropertyName == nameof(DetailViewModel.SelectedSeasonId))
        {
            positionedSeason = null;
            positionedEpisode = null;
            CancelEpisodePosition();
        }
        if (e.PropertyName == nameof(DetailViewModel.Logo))
        {
            logoReady = false;
            // x:Bind 可能先触发已解码图片的同步 ImageOpened；重新设置来源让标题状态
            // 与本次来源对应，同时在高对比下取消该来源。
            LogoArt.Source = null;
            ApplyContrast(highContrast);
        }
        if (e.PropertyName == nameof(DetailViewModel.HasLogo) && highContrast) ApplyContrast(true);
        if (e.PropertyName == nameof(DetailViewModel.Backdrop)) _ = LoadBackdropAsync();
        if (e.PropertyName == nameof(DetailViewModel.Meta)) ApplyMeta();
        if (e.PropertyName == nameof(DetailViewModel.Overview)) ApplyOverview();
        if (e.PropertyName == nameof(DetailViewModel.ProgressFraction)) ApplyProgress();
        if (e.PropertyName == nameof(DetailViewModel.PlayLabel)) AnimatePlayButtonWidth();
        if (e.PropertyName == nameof(DetailViewModel.IsStarting)) ApplyStarting();
        if (e.PropertyName == nameof(DetailViewModel.IsLoadingMore) && !ViewModel.IsLoadingMore)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (disposed || !active) return;
                CheckLoadMore();
                UpdateEpisodeArrows();
            });
    }

    private void ApplyMeta()
    {
        var meta = ViewModel.Meta;
        MetaArea.Visibility = HeroArt.BuildMeta(MetaRow, meta.Rating, meta.Year, meta.Genres, meta.OfficialRating)
            ? Visibility.Visible : Visibility.Collapsed;
        ApplyOverview();
    }

    private void ApplyOverview()
    {
        overviewExpanded = false;
        OverviewText.MaxLines = 2;
        OverviewArea.Visibility = ViewModel.Overview.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateOverviewToggle();
    }

    private void OnOverviewTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args) => UpdateOverviewToggle();

    private void OnOverviewToggleClick(object sender, RoutedEventArgs e)
    {
        overviewExpanded = !overviewExpanded;
        OverviewText.MaxLines = overviewExpanded ? 0 : 2;
        UpdateOverviewToggle();
    }

    private void UpdateOverviewToggle()
    {
        var show = ViewModel.Overview.Length > 0 && (overviewExpanded || OverviewText.IsTextTrimmed);
        OverviewToggleButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        OverviewToggleText.Text = overviewExpanded ? "收起" : "展开";
        AutomationProperties.SetName(OverviewToggleButton, overviewExpanded ? "收起简介" : "展开完整简介");
    }

    private void ApplyProgress()
    {
        ShownPlayProgress = ViewModel.ProgressFraction;
        PlayProgressArc.StrokeDashArray = [Math.Max(ShownPlayProgress, 0) * RingDashUnits, 1000];
    }

    /// <summary>正在启动播放：圆钮轻轻呼吸，不换图标，也不加转圈。</summary>
    private void ApplyStarting()
    {
        var visual = ElementCompositionPreview.GetElementVisual(PlayButton);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1;
        if (!active || !IsLoaded || disposed || !window.IsActive || !Motion.IsActive(this) ||
            Motion.IsEntranceSuppressed(PlayButton) || highContrast || !ViewModel.IsStarting ||
            !(motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled)) return;
        using var pulse = visual.Compositor.CreateScalarKeyFrameAnimation();
        pulse.InsertKeyFrame(0, 1);
        pulse.InsertKeyFrame(0.5f, 0.55f);
        pulse.InsertKeyFrame(1, 1);
        pulse.Duration = TimeSpan.FromSeconds(1.6);
        pulse.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("Opacity", pulse);
    }

    private void RestoreSelection()
    {
        if (!ViewModel.HasContent || pendingRestore is not { } saved) return;
        pendingRestore = null;
        ViewModel.RestoreSelection(saved.SeasonId, saved.EpisodeId);
    }

    private void OnTargetEpisodeAvailable(object? sender, EventArgs e) => RequestEpisodePosition();

    internal static Visibility SeasonSkeletonVisibility(bool loading, int seasonCount) =>
        loading && seasonCount == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnEpisodeTrackSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (EpisodeSkeleton.Visibility == Visibility.Visible)
            CardSkeleton.FitRail(EpisodeSkeleton, e.NewSize.Width, landscape: true, episode: true);
    }

    private void OnPeopleTrackSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (PeopleSkeleton.Visibility == Visibility.Visible)
            CardSkeleton.FitPeopleRail(PeopleSkeleton, e.NewSize.Width);
    }

    private void ApplyEpisodeTrack(bool animateReveal = true)
    {
        var seasonLoading = ViewModel.IsSeriesLoading && ViewModel.Seasons.Count == 0;
        var seasonRevealing = animateReveal && seasonWasLoading && !seasonLoading && ViewModel.Seasons.Count > 0;
        seasonWasLoading = seasonLoading;
        if (seasonRevealing) AnimateReveal(SeasonScroller, riseY: 0f);

        var loading = ViewModel.IsEpisodesLoading || (ViewModel.IsSeriesLoading && ViewModel.Episodes.Count == 0);
        var revealing = animateReveal && episodeTrackWasLoading && !loading && ViewModel.Episodes.Count > 0;
        episodeTrackWasLoading = loading;
        EpisodeSkeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        EpisodeScroller.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        if (loading)
        {
            ResetRevealVisual(EpisodeScroller);
            CardSkeleton.FitRail(EpisodeSkeleton, EpisodeTrack.ActualWidth, landscape: true, episode: true);
        }
        else if (revealing)
        {
            AnimateReveal(EpisodeScroller, riseY: 0f);
        }
    }

    private void ApplyPeopleTrack(bool animateReveal = true)
    {
        var loading = ViewModel.IsPeopleLoading && !ViewModel.HasPeople;
        var revealing = animateReveal && peopleTrackWasLoading && !loading && ViewModel.HasPeople;
        peopleTrackWasLoading = loading;
        PeopleSkeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        PeopleScroller.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        if (loading)
        {
            ResetRevealVisual(PeopleScroller);
            CardSkeleton.FitPeopleRail(PeopleSkeleton, PeopleTrack.ActualWidth);
        }
        else if (revealing)
        {
            AnimateReveal(PeopleScroller, riseY: 0f);
        }
    }

    private bool CanAnimateReveal => active && IsLoaded && !disposed && !highContrast && window.IsActive
        && Motion.IsActive(this) && !Motion.IsEntranceSuppressed(this)
        && (motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled);

    private void AnimateReveal(UIElement target, float riseY)
    {
        if (!CanAnimateReveal) { ResetRevealVisual(target); return; }
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        visual.StopAnimation("Opacity");
        visual.Properties.StopAnimation("Translation");
        visual.Opacity = 0f;
        visual.Properties.InsertVector3("Translation", new Vector3(0, riseY, 0));
        var compositor = visual.Compositor;
        using var easing = Motion.CreateEasing(compositor, Motion.EaseOut);
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = Motion.Feedback;
        fade.InsertKeyFrame(1f, 1f, easing);
        visual.StartAnimation("Opacity", fade);
        if (riseY != 0f)
        {
            using var move = compositor.CreateVector3KeyFrameAnimation();
            move.Duration = Motion.Feedback;
            move.InsertKeyFrame(1f, Vector3.Zero, easing);
            visual.Properties.StartAnimation("Translation", move);
        }
    }

    private static void ResetRevealVisual(UIElement target)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        visual.StopAnimation("Opacity");
        visual.Properties.StopAnimation("Translation");
        visual.Opacity = 1f;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    private void CancelEpisodePosition()
    {
        selectionGeneration++;
        episodePositioning?.Cancel();
        episodePositioning?.Dispose();
        episodePositioning = null;
    }

    private void RequestEpisodePosition()
    {
        if (!active || !IsLoaded || disposed || ViewModel.SelectedEpisodeId is not { } id) return;
        var season = ViewModel.SelectedSeasonId;
        if (positionedSeason == season && positionedEpisode == id) return;
        CancelEpisodePosition();
        var operation = new CancellationTokenSource();
        episodePositioning = operation;
        _ = PositionEpisodeAsync(season, id, selectionGeneration, operation);
    }

    private async Task PositionEpisodeAsync(string? season, string id, int generation, CancellationTokenSource operation)
    {
        var token = operation.Token;
        try
        {
            await GridLoader.NextRenderAsync(token);
            token.ThrowIfCancellationRequested();
            if (!active || !IsLoaded || disposed || generation != selectionGeneration ||
                ViewModel.SelectedSeasonId != season || ViewModel.SelectedEpisodeId != id) return;
            for (var index = 0; index < ViewModel.Episodes.Count; index++)
            {
                if (ViewModel.Episodes[index].Id != id) continue;
                var left = EpisodeRepeater.Margin.Left + index * episodeRail.Pitch;
                var right = left + (double)Application.Current.Resources["LandscapeWidth"];
                var offset = EpisodeScroller.HorizontalOffset;
                if (left < offset) offset = left;
                else if (right > offset + EpisodeScroller.ViewportWidth) offset = right - EpisodeScroller.ViewportWidth;
                var animate = animateEpisodePosition && (motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled);
                EpisodeScroller.ScrollTo(Math.Clamp(offset, 0, EpisodeScroller.ScrollableWidth), 0, animate ? Animated : Instant);
                positionedSeason = season;
                positionedEpisode = id;
                break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (active && !disposed && generation == selectionGeneration) transitions.ReportFailure(error);
        }
        finally
        {
            if (ReferenceEquals(episodePositioning, operation))
            {
                episodePositioning = null;
                operation.Dispose();
            }
        }
    }

    private void CancelBackdrop()
    {
        backdropGeneration++;
        backdropRequested = false;
        backdropLoading?.Cancel();
        backdropLoading?.Dispose();
        backdropLoading = null;
    }

    private async Task LoadBackdropAsync()
    {
        if (!active || !IsLoaded || disposed || highContrast || XamlRoot is null || owner is not { } current ||
            (!ViewModel.HasContent && !ViewModel.HasError)) return;
        var image = ViewModel.HasContent ? ViewModel.Backdrop as ImageRef : null;
        var width = transitions.Backdrop?.RequiredDecodeWidth ?? 0;
        if (backdropRequested && Equals(requestedBackdrop, image) && requestedDecodeWidth >= width) return;
        CancelBackdrop();
        backdropRequested = true;
        requestedBackdrop = image;
        requestedDecodeWidth = width;
        var generation = backdropGeneration;
        var operation = new CancellationTokenSource();
        backdropLoading = operation;
        var token = operation.Token;
        PreparedBackdrop? prepared = null;
        try
        {
            prepared = await transitions.PrepareBackdropAsync(current, image, width, token);
            token.ThrowIfCancellationRequested();
            if (prepared is null || disposed || !active || generation != backdropGeneration || !ReferenceEquals(owner, current)) return;
            UpdateBackdropGeometry();
            var ready = prepared;
            prepared = null; // Commit consumes the prepared result, including a rejected owner.
            await transitions.CommitBackdropAsync(current, ready, motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (active && !disposed && generation == backdropGeneration && ReferenceEquals(owner, current))
                transitions.ReportFailure(error);
        }
        finally
        {
            prepared?.Dispose();
            if (ReferenceEquals(backdropLoading, operation))
            {
                backdropLoading = null;
                operation.Dispose();
            }
        }
    }

    private void PresentContent()
    {
        if (!ViewModel.HasContent || contentPresented) return;
        contentPresented = true;
        SettleContent();
        if (!active || !IsLoaded || disposed || highContrast || !window.IsActive || !Motion.IsActive(this) ||
            Motion.IsEntranceSuppressed(this) || !(motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled)) return;
        Motion.SetEntranceSuppressed(Scroller, true);
        var visual = ElementCompositionPreview.GetElementVisual(Scroller);
        visual.Opacity = 0;
        using var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        using var easing = Motion.CreateEasing(visual.Compositor, Motion.EaseOut);
        fade.Duration = Motion.Feedback;
        fade.InsertKeyFrame(1, 1, easing);
        var generation = contentGeneration;
        var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        contentBatch = batch;
        batch.Completed += (_, _) =>
        {
            if (generation != contentGeneration || !ReferenceEquals(contentBatch, batch)) return;
            SettleContent();
            ApplyStarting();
        };
        visual.StartAnimation("Opacity", fade);
        batch.End();
    }

    private void SettleContent()
    {
        contentGeneration++;
        contentBatch?.Dispose();
        contentBatch = null;
        var visual = ElementCompositionPreview.GetElementVisual(Scroller);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1;
        Motion.SetEntranceSuppressed(Scroller, false);
    }

    void IMotionParticipant.SettleMotion() => SettleMotion();

    private void OnPlayButtonSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!playWidthAnimating && e.NewSize.Width > 0) lastPlayWidth = e.NewSize.Width;
    }

    /// <summary>主播放胶囊文案变化（如「播放」↔「播放 第 1 集」）时，纯 GPU 裁剪胶囊平滑伸缩并带动右侧次钮同步滑移。</summary>
    private void AnimatePlayButtonWidth()
    {
        if (disposed || !active || !IsLoaded || !ViewModel.HasContent) return;
        var fromWidth = playWidthAnimating && playWidthGeometry is not null ? playWidthGeometry.Size.X : lastPlayWidth;
        if (fromWidth <= 0)
        {
            SettlePlayWidth();
            return;
        }
        var canAnimate = !highContrast && window.IsActive && Motion.IsActive(this) &&
            (motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled);
        if (!canAnimate)
        {
            SettlePlayWidth();
            return;
        }

        // 先停止旧动画并按自然内容宽度精确测量目标宽，不触发逐帧重排。
        ReleasePlayWidthResources();
        PlayButton.Width = double.NaN;
        PlayLabelText.Text = ViewModel.PlayLabel;
        PlayButton.Measure(new Windows.Foundation.Size(double.PositiveInfinity, PlayButton.Height));
        var toWidth = Math.Ceiling(PlayButton.DesiredSize.Width);
        var height = (float)(PlayButton.ActualHeight > 0 ? PlayButton.ActualHeight : PlayButton.Height);
        if (toWidth <= 0 || height <= 0 || Math.Abs(toWidth - fromWidth) < 2)
        {
            SettlePlayWidth();
            return;
        }

        playWidthAnimating = true;
        var shrinking = toWidth < fromWidth;
        if (shrinking) PlayButton.Width = fromWidth;

        var playVisual = ElementCompositionPreview.GetElementVisual(PlayButton);
        var compositor = playVisual.Compositor;
        var radius = height / 2f;
        var geometry = compositor.CreateRoundedRectangleGeometry();
        geometry.CornerRadius = new Vector2(radius, radius);
        geometry.Size = new Vector2((float)fromWidth, height);
        var clip = compositor.CreateGeometricClip(geometry);
        playVisual.Clip = clip;
        playWidthGeometry = geometry;
        playWidthClip = clip;

        var generation = ++playWidthGeneration;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        playWidthBatch = batch;
        batch.Completed += (_, _) =>
        {
            if (generation != playWidthGeneration || !ReferenceEquals(playWidthBatch, batch)) return;
            SettlePlayWidth();
            if (PlayButton.ActualWidth > 0) lastPlayWidth = PlayButton.ActualWidth;
        };

        using var easing = Motion.CreateEasing(compositor, Motion.EaseOut);
        using var sizeAnim = compositor.CreateVector2KeyFrameAnimation();
        sizeAnim.Duration = Motion.Content;
        sizeAnim.InsertKeyFrame(0f, new Vector2((float)fromWidth, height));
        sizeAnim.InsertKeyFrame(1f, new Vector2((float)toWidth, height), easing);
        geometry.StartAnimation("Size", sizeAnim);

        var deltaX = (float)(shrinking ? toWidth - fromWidth : fromWidth - toWidth);
        AnimateSiblingShift(compositor, ReplayButton, shrinking ? 0f : deltaX, shrinking ? deltaX : 0f, easing);
        AnimateSiblingShift(compositor, VersionButton, shrinking ? 0f : deltaX, shrinking ? deltaX : 0f, easing);

        var labelVisual = ElementCompositionPreview.GetElementVisual(PlayLabelText);
        labelVisual.StopAnimation("Opacity");
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = Motion.Feedback;
        fade.InsertKeyFrame(0f, 0.25f);
        fade.InsertKeyFrame(1f, 1f, easing);
        labelVisual.StartAnimation("Opacity", fade);

        batch.End();
    }

    private static void AnimateSiblingShift(Compositor compositor, UIElement sibling, float fromX, float toX, CompositionEasingFunction easing)
    {
        if (sibling.Visibility != Visibility.Visible) return;
        var visual = ElementCompositionPreview.GetElementVisual(sibling);
        visual.Properties.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", new Vector3(fromX, 0, 0));
        using var shift = compositor.CreateVector3KeyFrameAnimation();
        shift.Duration = Motion.Content;
        shift.InsertKeyFrame(1f, new Vector3(toX, 0, 0), easing);
        visual.Properties.StartAnimation("Translation", shift);
    }

    private void SettlePlayWidth()
    {
        playWidthGeneration++;
        playWidthAnimating = false;
        ReleasePlayWidthResources();
        PlayButton.Width = double.NaN;
        ResetSiblingShift(ReplayButton);
        ResetSiblingShift(VersionButton);
        var labelVisual = ElementCompositionPreview.GetElementVisual(PlayLabelText);
        labelVisual.StopAnimation("Opacity");
        labelVisual.Opacity = 1f;
    }

    private void ReleasePlayWidthResources()
    {
        playWidthBatch?.Dispose();
        playWidthBatch = null;
        if (PlayButton is not null) ElementCompositionPreview.GetElementVisual(PlayButton).Clip = null;
        playWidthClip?.Dispose();
        playWidthClip = null;
        playWidthGeometry?.Dispose();
        playWidthGeometry = null;
    }

    private static void ResetSiblingShift(UIElement sibling)
    {
        var visual = ElementCompositionPreview.GetElementVisual(sibling);
        visual.Properties.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    private void SettleMotion()
    {
        StopRailScrolling();
        SettleContent();
        SettlePlayWidth();
        ResetRevealVisual(SeasonScroller);
        ResetRevealVisual(EpisodeScroller);
        ResetRevealVisual(PeopleScroller);
        var play = ElementCompositionPreview.GetElementVisual(PlayButton);
        play.StopAnimation("Opacity");
        play.Opacity = 1;
    }

    void IHeroTransitionPage.PrepareHeroEntrance()
    {
        // 从首页 Hero 点入：共享文案从偏下（首页位置）轻盈上移到位，操作钮与对齐卡片区自然浮现。
        HeroArt.SetLayerVisual(Copy, 0f, 52f);
        HeroArt.SetLayerVisual(Actions, 0f, 10f);
        HeroArt.SetLayerVisual(BodyContent, 0f, 6f);
    }

    void IHeroTransitionPage.AnimateHeroTransition(Compositor compositor, bool incoming)
    {
        if (incoming)
        {
            HeroArt.AnimateLayer(compositor, Copy, 1f, 0f, Motion.Content, Motion.EaseOut);
            HeroArt.AnimateLayer(compositor, Actions, 1f, 0f, Motion.Content, Motion.EaseOut, TimeSpan.FromMilliseconds(40));
            HeroArt.AnimateLayer(compositor, BodyContent, 1f, 0f, Motion.Content, Motion.EaseOut);
        }
        else
        {
            // 返回首页同一张 Hero：文案顺势下移回首页位置，操作钮与卡片区轻柔淡出。
            HeroArt.AnimateLayer(compositor, Copy, 0f, 48f, Motion.Feedback, Motion.EaseOut);
            HeroArt.AnimateLayer(compositor, Actions, 0f, 10f, Motion.Exit, Motion.EaseIn);
            HeroArt.AnimateLayer(compositor, BodyContent, 0f, 0f, Motion.Exit, Motion.EaseIn);
        }
    }

    void IHeroTransitionPage.ResetHeroTransition()
    {
        HeroArt.SetLayerVisual(Copy, 1f, 0f);
        HeroArt.SetLayerVisual(Actions, 1f, 0f);
        HeroArt.SetLayerVisual(BodyContent, 1f, 0f);
    }

    private void OnMotionChanged(bool enabled)
    {
        if (enabled) return;
        SettleMotion();
    }

    private void OnWindowActiveChanged(object? sender, EventArgs e)
    {
        if (window.IsActive) ApplyStarting();
        else SettleMotion();
    }

    private void StopRailScrolling()
    {
        episodeRail.Stop();
        peopleRail?.Stop();
    }

    private void OnLogoOpened(object? sender, EventArgs e)
    {
        logoReady = true;
        Heading.Visibility = highContrast ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnPlayClick(object sender, RoutedEventArgs e) => await ViewModel.PlayAsync();
    private async void OnReplayClick(object sender, RoutedEventArgs e) => await ViewModel.PlayAsync(fromBeginning: true);

    private void OnVersionClick(object sender, RoutedEventArgs e)
    {
        var target = ViewModel.PlayItemId;
        var menu = new MenuFlyout();
        Add("自动选择", null);
        foreach (var version in ViewModel.Versions) Add(version.Label, version.Key);
        menu.ShowAt(VersionButton);

        void Add(string label, string? key)
        {
            var option = new ToggleMenuFlyoutItem { Text = label, IsChecked = key == ViewModel.VersionKey };
            option.Click += (_, _) => ViewModel.SelectVersion(target, key);
            menu.Items.Add(option);
        }
    }
    private void OnRetryClick(object sender, RoutedEventArgs e) => _ = ViewModel.RefreshAsync();
    private void OnLoadMoreClick(object sender, RoutedEventArgs e) => _ = ViewModel.LoadMoreAsync();

    private void OnSeasonClick(object sender, RoutedEventArgs e)
    {
        if (!active || sender is not FrameworkElement { Tag: string id }) return;
        if (sender is ToggleButton seasonButton) seasonButton.IsChecked = true;
        var sameSeason = ViewModel.SelectedSeasonId == id;
        CancelEpisodePosition();
        ViewModel.SelectSeason(id);
        if (sameSeason) return;
        animateEpisodePosition = true;
        EpisodeScroller.ScrollTo(0, 0, Instant);
        RequestEpisodePosition();
    }

    private void OnEpisodeClick(object sender, RoutedEventArgs e)
    {
        if (!active || sender is not EpisodeCard { Episode: { } episode }) return;
        CancelEpisodePosition();
        animateEpisodePosition = true;
        ViewModel.SelectEpisode(episode.Id);
        RequestEpisodePosition();
    }

    private async void OnEpisodePlayClick(object sender, RoutedEventArgs e)
    {
        if (sender is EpisodeCard { Episode: { } episode }) await ViewModel.PlayEpisodeAsync(episode.Id);
    }

    private void OnEpisodesLeftClick(object sender, RoutedEventArgs e) => episodeRail?.Page(-1);
    private void OnEpisodesRightClick(object sender, RoutedEventArgs e) => episodeRail?.Page(1);
    private void OnPeopleLeftClick(object sender, RoutedEventArgs e) => peopleRail?.Page(-1);
    private void OnPeopleRightClick(object sender, RoutedEventArgs e) => peopleRail?.Page(1);

    private sealed record DetailViewState(string? SeasonId, string? EpisodeId);
}
