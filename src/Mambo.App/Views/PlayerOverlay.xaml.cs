using System.ComponentModel;
using System.Numerics;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Mambo.App.Video;
using Mambo.App.ViewModels;
using Mambo.Core.Contracts;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Mambo.App.Views;

/// <summary>一个会话的 XAML 播放层；与下方浏览页同时存活，全部引擎控制经过契约。</summary>
public sealed partial class PlayerOverlay : UserControl, IDisposable
{
    private static readonly double[] Rates = [.5, .75, 1, 1.25, 1.5, 2];
    private readonly IPlaybackSession session;
    private readonly WindowContext window;
    private readonly ToastService toasts;
    private readonly ISettingsService settings;
    private readonly IBulletChatService bulletChat;
    private readonly DispatcherQueueTimer clock;
    private readonly DispatcherQueueTimer singleClick;
    private readonly InputSystemCursor arrow = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    private readonly CancellationTokenSource lifetime = new();
    private readonly WindowMotionObserver motionObserver;
    private readonly PopupTransition bigPlayTransition;
    private readonly PopupTransition upNextTransition;
    private readonly PopupTransition episodeTransition;
    private readonly long episodeVisibilityToken;
    private bool episodesAvailable;
    private readonly List<WeakReference<Button>> episodeButtons = [];
    private readonly List<(UIElement Element, RoutedEvent Event, object Handler)> routedHandlers = [];
    private ScalarKeyFrameAnimation? chromeAnimation;
    private CubicBezierEasingFunction? chromeEasing;
    private CompositionScopedBatch? chromeBatch;
    private ScalarKeyFrameAnimation? hintAnimation;
    private CubicBezierEasingFunction? hintEasing;
    private CompositionScopedBatch? hintBatch;
    private ScalarKeyFrameAnimation? pulseAnimation;
    private ScalarKeyFrameAnimation? pingFadeAnimation;
    private Vector3KeyFrameAnimation? pingAnimation;
    private CompositionRoundedRectangleGeometry? viewportClipGeometry;
    private CompositionGeometricClip? viewportClip;
    private bool openingAnimationRunning;
    private bool bufferingAnimationRunning;
    private long hintUntil;
    private bool hintFading;
    private bool transitionActive;
    private bool episodePanelCollapsed;
    private bool seekPointerInside;
    private int seekEditVersion;
    private double seekHoverFraction;
    private long lastActivity;
    private long ignoreTapUntil;
    private bool pointerInside;
    private bool pointerPressed;
    private bool chromeVisible;
    private bool settingControls;
    private bool draggingSeek;
    private bool disposed;
    private bool presentationFrozen;
    private bool closing;
    private bool attached;
    private string? previousErrorCode;
    private AppError? previousVideoQualityError;
    private bool dragVolume;
    private Task layoutSave = Task.CompletedTask;
    private bool volumePointerInside;
    private bool volumePopupPointerInside;
    private double seekTipSeconds;

    public PlayerOverlay(IPlaybackSession session, WindowContext window, ToastService toasts, ISettingsService settings, IBulletChatService bulletChat)
    {
        this.session = session;
        this.window = window;
        this.toasts = toasts;
        this.settings = settings;
        this.bulletChat = bulletChat;
        ViewModel = new(session);
        if (session is ILocalPlaybackImages local) localSeekImages = new(local.Images);
        InitializeComponent();
        Surface.EffectiveCornerRadiusChanged += OnEffectiveCornerRadiusChanged;
        SubtitlesPanel.EnableSubtitleControls(session);
        BulletChatPanel.Initialize(bulletChat, settings, () => ViewModel.Snapshot.Entry is { } entry ? entry.SeriesName ?? entry.Title : null);
        BulletChatView.Apply(settings.Current.BulletChat);
        episodePanelCollapsed = settings.Current.EpisodePanelCollapsed;
        motionObserver = new(window, DispatcherQueue, OnMotionChanged);
        // 大播放钮在控制层里，只淡变；即将播放卡片是独立弹层，带 4 DIP 位移。
        bigPlayTransition = new(BigPlay, rise: 0);
        upNextTransition = new(UpNext);
        // 选集栏只淡变；它一折叠或出现，画面卡片就跟着改右边距
        episodeTransition = new(EpisodePanel, rise: 0);
        episodeVisibilityToken = EpisodePanel.RegisterPropertyChangedCallback(VisibilityProperty, OnEpisodePanelVisibilityChanged);
        EpisodeListScroll.Visibility = settings.Current.UseEpisodeGrid ? Visibility.Collapsed : Visibility.Visible;
        EpisodeGridScroll.Visibility = settings.Current.UseEpisodeGrid ? Visibility.Visible : Visibility.Collapsed;
        ApplyEpisodeLayoutVisuals(settings.Current.UseEpisodeGrid);
        ElementCompositionPreview.SetIsTranslationEnabled(VolumeCardHost, true);
        clock = DispatcherQueue.CreateTimer();
        clock.Interval = TimeSpan.FromMilliseconds(100);
        clock.Tick += OnClock;
        singleClick = DispatcherQueue.CreateTimer();
        singleClick.Interval = TimeSpan.FromMilliseconds(250);
        singleClick.IsRepeating = false;
        singleClick.Tick += OnSingleClick;
        RegisterRoutedHandler(this, PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown));
        RegisterRoutedHandler(this, PointerPressedEvent, new PointerEventHandler(OnAnyPointerPressed));
        RegisterRoutedHandler(SeekSlider, PointerPressedEvent, new PointerEventHandler(OnSeekPressed));
        RegisterRoutedHandler(SeekSlider, PointerReleasedEvent, new PointerEventHandler(OnSeekReleased));
        RegisterRoutedHandler(SeekSlider, PointerCaptureLostEvent, new PointerEventHandler(OnSeekCaptureLost));
        RegisterRoutedHandler(SeekHost, PointerMovedEvent, new PointerEventHandler(OnSeekPointerMoved));
        RegisterRoutedHandler(SeekHost, PointerEnteredEvent, new PointerEventHandler(OnSeekPointerMoved));
        RegisterRoutedHandler(SeekHost, PointerExitedEvent, new PointerEventHandler(OnSeekPointerExited));
        RegisterRoutedHandler(VolumeSlider, PointerPressedEvent, new PointerEventHandler((_, _) => dragVolume = true));
        RegisterRoutedHandler(VolumeSlider, PointerReleasedEvent, new PointerEventHandler(OnVolumeDragEnded));
        RegisterRoutedHandler(VolumeSlider, PointerCanceledEvent, new PointerEventHandler(OnVolumeDragEnded));
        RegisterRoutedHandler(VolumeSlider, PointerCaptureLostEvent, new PointerEventHandler(OnVolumeDragEnded));
        RegisterRoutedHandler(Chrome, PointerMovedEvent, new PointerEventHandler((_, _) => { pointerInside = true; Activity(); }));
        RegisterRoutedHandler(Chrome, PointerPressedEvent, new PointerEventHandler((_, _) => { pointerPressed = true; Activity(); }));
        RegisterRoutedHandler(EpisodePanel, PointerEnteredEvent, new PointerEventHandler(OnEpisodePanelPointerEntered));
        RegisterRoutedHandler(EpisodePanel, PointerMovedEvent, new PointerEventHandler(OnEpisodePanelPointerEntered));
        RegisterRoutedHandler(this, PointerReleasedEvent, new PointerEventHandler(OnAnyPointerReleased));
        RegisterRoutedHandler(this, PointerCanceledEvent, new PointerEventHandler(OnAnyPointerReleased));
        RegisterRoutedHandler(this, PointerCaptureLostEvent, new PointerEventHandler(OnAnyPointerReleased));
        session.SnapshotChanged += OnSnapshotChanged;
        ViewModel.PropertyChanged += OnProjectionChanged;
        bulletChat.Changed += OnBulletChatChanged;
        settings.Changed += OnBulletChatSettingsChanged;
        BulletChatPanel.PreviewChanged += OnBulletChatPreview;
        BulletChatPanel.Completed += OnBulletChatPanelCompleted;
        window.PresentationChanged += OnPresentationChanged;
        window.ActiveChanged += OnWindowActiveChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        EpisodeList.ElementPrepared += OnEpisodeElementPrepared;
        EpisodeGrid.ElementPrepared += OnEpisodeElementPrepared;
        OnSnapshotChanged(null, EventArgs.Empty);
    }

    public PlayerViewModel ViewModel { get; }
    public VideoSurface VideoSurface => Surface;
    internal IPlaybackSession Session => session;
    internal bool EpisodePanelVisible => EpisodePanel.Visibility == Visibility.Visible;
    internal bool EpisodePanelCollapsed => episodePanelCollapsed;
    internal bool CanToggleEpisodes => episodesAvailable;
    internal FrameworkElement ViewportElement => VideoViewport;
    internal bool KeyHintVisible => KeyHint.Visibility == Visibility.Visible;
    internal bool HasOpenMenu => openMenuContent is not null;
    internal bool SeekTipVisible => SeekTip.Visibility == Visibility.Visible;
    internal Task PendingPreferenceSave => layoutSave;
    public event EventHandler? TitleChanged;
    public event EventHandler? LayoutChanged;

    public void SetLiveResize(bool active)
    {
        if (!disposed && !presentationFrozen) Surface.SetLiveResize(active);
    }

    public void SetTransitionActive(bool active)
    {
        if (disposed || presentationFrozen || transitionActive == active) return;
        transitionActive = active;
        IsHitTestVisible = !active;
        if (active)
        {
            ResetSeekInteraction();
            CloseVolume();
            Surface.Detach();
            attached = false;
            Surface.Visibility = Visibility.Collapsed;
            UpdateBulletChat();
            clock.Stop();
            singleClick.Stop();
            HideMenus(restoreFocus: false, animate: false);
            // The fold presents this XAML, not the detached video. Keep the existing
            // controls readable without starting a second entrance animation.
            SetChrome(true, animate: false);
            StopHintAnimation();
            KeyHint.Visibility = Visibility.Collapsed;
        }
        else
        {
            SetChrome(ShouldShowChrome(), animate: false);
            OnSnapshotChanged(null, EventArgs.Empty);
            if (IsLoaded && !closing) clock.Start();
        }
        UpdateStatus();
    }

    public async Task CloseAsync()
    {
        if (closing || disposed || presentationFrozen) return;
        closing = true;
        ResetSeekInteraction();
        singleClick.Stop();
        CloseVolume();
        HideMenus(restoreFocus: false, animate: false);
        window.SetPlaybackActive(false);
        Surface.Detach();
        attached = false;
        Surface.Visibility = Visibility.Collapsed;
        UpdateBulletChat();
        StopHintAnimation();
        KeyHint.Visibility = Visibility.Collapsed;
        SetChrome(true, animate: false);
        SettleOverlays();
        StopStateAnimations();
        try
        {
            await FlushPreferencesAsync();
            if (disposed || presentationFrozen) return;
            await session.CloseAsync();
        }
        catch (AppException ex)
        {
            toasts.Show(ToastKind.Error, ex.Error.Message);
            if (disposed || presentationFrozen) return;
            closing = false;
            OnSnapshotChanged(null, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            if (disposed || presentationFrozen) return;
            closing = false;
            OnSnapshotChanged(null, EventArgs.Empty);
        }
    }

    /// <summary>先释放活动资源，只留下翻折退场所需的静态 XAML；此方法不等待任何异步操作。</summary>
    internal void FreezeForClose()
    {
        if (disposed || presentationFrozen) return;
        ReleaseActiveResources();
    }

    private void ReleaseActiveResources()
    {
        if (presentationFrozen) return;
        ResetSeekInteraction();
        if (seekFrameTimer is not null) seekFrameTimer.Tick -= OnSeekFrameTick;
        seekFrameCache.Clear();
        localSeekImages?.Dispose();
        CloseVolume();
        closing = true;
        // An idle player can have no visible controls. Resolve its static closing
        // face before freezing; otherwise detaching video leaves only black canvas.
        SetChrome(true, animate: false);
        // 选集栏先落到终态，画面卡片的右边距才和冻结面一致
        episodeTransition.Settle();
        EpisodePanel.UnregisterPropertyChangedCallback(VisibilityProperty, episodeVisibilityToken);
        presentationFrozen = true;
        Surface.EffectiveCornerRadiusChanged -= OnEffectiveCornerRadiusChanged;
        UpdateViewportClip();
        seekEditVersion++;
        Bindings.StopTracking();
        session.SnapshotChanged -= OnSnapshotChanged;
        ViewModel.PropertyChanged -= OnProjectionChanged;
        bulletChat.Changed -= OnBulletChatChanged;
        settings.Changed -= OnBulletChatSettingsChanged;
        BulletChatPanel.PreviewChanged -= OnBulletChatPreview;
        BulletChatPanel.Completed -= OnBulletChatPanelCompleted;
        BulletChatPanel.Dispose();
        SubtitlesPanel.DisposeSubtitleControls();
        AudioPanel.DisposeSubtitleControls();
        RatePanel.DisposeSubtitleControls();
        VideoQualityPanel.DisposeSubtitleControls();
        ViewModel.Dispose();
        window.PresentationChanged -= OnPresentationChanged;
        window.ActiveChanged -= OnWindowActiveChanged;
        motionObserver.Dispose();
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        foreach (var registration in routedHandlers)
            registration.Element.RemoveHandler(registration.Event, registration.Handler);
        routedHandlers.Clear();
        DetachXamlEvents();
        clock.Stop();
        singleClick.Stop();
        clock.Tick -= OnClock;
        singleClick.Tick -= OnSingleClick;
        SettleChrome();
        SettleOverlays();
        SettleHint();
        StopStateAnimations();
        DisposeMenuTransition();
        IsHitTestVisible = false;
        DisableFrozenInput(this);
        draggingSeek = false;
        dragVolume = false;
        pointerPressed = false;
        Surface.Detach();
        attached = false;
        Surface.Dispose();
        VideoHost.Children.Remove(Surface);
        BulletChatView.Dispose();
        VideoHost.Children.Remove(BulletChatView);
        // 已确认的布局写入不使用 lifetime，Shell 仍可等待 PendingPreferenceSave。
        lifetime.Cancel();
        lifetime.Dispose();
        ProtectedCursor = null;
        window.SetPlaybackActive(false);
        arrow.Dispose();
        TitleChanged = null;
        LayoutChanged = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        ReleaseActiveResources();
        disposed = true;
        bigPlayTransition.Dispose();
        upNextTransition.Dispose();
        episodeTransition.Dispose();
        EpisodeList.ElementPrepared -= OnEpisodeElementPrepared;
        EpisodeGrid.ElementPrepared -= OnEpisodeElementPrepared;
        DetachXamlEvents();
        EpisodeList.ItemsSource = null;
        EpisodeGrid.ItemsSource = null;
        ElementCompositionPreview.GetElementVisual(VideoViewport).Clip = null;
        viewportClip?.Dispose(); viewportClip = null;
        viewportClipGeometry?.Dispose(); viewportClipGeometry = null;
        Content = null;
    }

    private static void DisableFrozenInput(DependencyObject node)
    {
        AutomationProperties.SetAccessibilityView(node, AccessibilityView.Raw);
        if (node is Control control) control.IsTabStop = false;
        if (node is UIElement element) element.ReleasePointerCaptures();
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            DisableFrozenInput(VisualTreeHelper.GetChild(node, index));
    }

    private void DetachXamlEvents()
    {
        // XAML Connect attaches instance delegates to controls. A cached native peer
        // must not keep a permanently closed player alive through these delegates.
        InputSurface.Tapped -= OnSurfaceTapped;
        InputSurface.DoubleTapped -= OnSurfaceDoubleTapped;
        InputSurface.PointerMoved -= OnSurfacePointerMoved;
        InputSurface.PointerEntered -= OnSurfacePointerEntered;
        InputSurface.PointerExited -= OnSurfacePointerExited;
        InputSurface.PointerPressed -= OnSurfacePointerPressed;
        InputSurface.PointerReleased -= OnSurfacePointerReleased;
        InputSurface.PointerCanceled -= OnSurfacePointerReleased;
        SeekHost.SizeChanged -= OnSeekHostSizeChanged;
        SeekTip.SizeChanged -= OnSeekTipSizeChanged;
        VideoViewport.SizeChanged -= OnViewportSizeChanged;
        SeekSlider.ValueChanged -= OnSeekValueChanged;
        VolumeSlider.ValueChanged -= OnVolumeChanged;
        VolumeHost.PointerEntered -= OnVolumeEntered;
        VolumeHost.PointerExited -= OnVolumeExited;
        VolumeHost.GotFocus -= OnVolumeGotFocus;
        VolumeHost.LostFocus -= OnVolumeLostFocus;
        VolumePopup.PointerEntered -= OnVolumeEntered;
        VolumePopup.PointerExited -= OnVolumeExited;
        VolumePopup.GotFocus -= OnVolumeGotFocus;
        VolumePopup.LostFocus -= OnVolumeLostFocus;
        VolumeCanvas.SizeChanged -= OnVolumeLayoutChanged;
        PlaybackActions.SizeChanged -= OnVolumeLayoutChanged;
        MenuCanvas.SizeChanged -= OnMenuLayoutChanged;
        MenuContent.SizeChanged -= OnMenuLayoutChanged;
        CloseButton.Click -= OnCloseClick;
        PreviousButton.Click -= OnPreviousClick;
        PauseButton.Click -= OnPauseClick;
        NextButton.Click -= OnNextClick;
        VideoQualityButton.Click -= OnMenuButtonClick;
        RateButton.Click -= OnMenuButtonClick;
        BulletChatButton.Click -= OnMenuButtonClick;
        SubtitlesButton.Click -= OnMenuButtonClick;
        AudioButton.Click -= OnMenuButtonClick;
        MuteButton.Click -= OnMuteClick;
        FullscreenButton.Click -= OnFullscreenClick;
        SlowOpeningCloseButton.Click -= OnCloseClick;
        BigPlay.Click -= OnPauseClick;
        RetryButton.Click -= OnRetryClick;
        ErrorCloseButton.Click -= OnCloseClick;
        UpNextPlayButton.Click -= OnNextClick;
        UpNextCancelButton.Click -= OnDismissUpNextClick;
        EpisodeListButton.Click -= OnEpisodeListClick;
        EpisodeGridButton.Click -= OnEpisodeGridClick;
        // A previously recycled episode button can also have an external native peer.
        foreach (var reference in episodeButtons)
            if (reference.TryGetTarget(out var button)) button.Click -= OnEpisodeClick;
        episodeButtons.Clear();
        DetachEpisodeTemplateEvents(EpisodeList);
        DetachEpisodeTemplateEvents(EpisodeGrid);
    }

    private void RegisterRoutedHandler(UIElement element, RoutedEvent routedEvent, object handler)
    {
        element.AddHandler(routedEvent, handler, true);
        routedHandlers.Add((element, routedEvent, handler));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (disposed || presentationFrozen) return;
        if (!transitionActive) Focus(FocusState.Programmatic);
        OnSnapshotChanged(null, EventArgs.Empty);
        UpdateControls();
        if (!transitionActive && !closing) clock.Start();
        OnPresentationChanged(null, EventArgs.Empty);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (disposed || presentationFrozen) return;
        ResetSeekInteraction();
        clock.Stop();
        singleClick.Stop();
        Surface.Detach();
        attached = false;
        Surface.Visibility = Visibility.Collapsed;
        HideMenus(restoreFocus: false, animate: false);
        StopHintAnimation();
        KeyHint.Visibility = Visibility.Collapsed;
        StopStateAnimations();
        SettleChrome();
        SettleOverlays();
        ProtectedCursor = arrow;
    }

    private void AttachSurface()
    {
        if (disposed || presentationFrozen || closing || transitionActive || !IsLoaded || attached || ViewModel.IsExternal) return;
        try { Surface.Attach(session); attached = true; }
        catch (AppException ex) { toasts.Show(ToastKind.Error, ex.Error.Message); }
    }

    private void OnSnapshotChanged(object? sender, EventArgs e)
    {
        if (disposed || presentationFrozen) return;
        if ((ViewModel.IsExternal || transitionActive || closing) && attached) { Surface.Detach(); attached = false; }
        else AttachSurface();
        Surface.Visibility = !transitionActive && !closing && !ViewModel.IsExternal ? Visibility.Visible : Visibility.Collapsed;
        window.SetPlaybackActive(!closing && ViewModel.CanControl && !ViewModel.IsPaused);
        if (ViewModel.IsFailed) SetChrome(true);
        UpdateControls();
        UpdateStatus();
        DrawBuffers();
        RefreshSeekTimeline();
        UpdateEpisodePanel();
        UpdateBulletChat();
        if (ReferenceEquals(openMenuContent, SubtitlesPanel)) RefreshSubtitlesMenu();
        if (ReferenceEquals(openMenuContent, AudioPanel)) RefreshAudioMenu();
        TitleChanged?.Invoke(this, EventArgs.Empty);
        if (ViewModel.IsFailed && ViewModel.Snapshot.Error is { } error && error.Code != previousErrorCode)
        {
            previousErrorCode = error.Code;
            var weakOwner = new WeakReference<PlayerOverlay>(this);
            toasts.Show(ToastKind.Error, "播放失败：" + error.Message, "重试", () =>
            {
                if (weakOwner.TryGetTarget(out var owner) && !owner.disposed && !owner.presentationFrozen) owner.Retry();
            });
        }
        else if (!ViewModel.IsFailed) previousErrorCode = null;
        var qualityError = ViewModel.Snapshot.VideoQualityError;
        if (!closing && qualityError is not null && qualityError != previousVideoQualityError)
            toasts.Show(ToastKind.Error, qualityError.Message);
        previousVideoQualityError = qualityError;
    }

    private void OnProjectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (disposed || presentationFrozen) return;
        if (e.PropertyName is nameof(PlayerViewModel.DisplayPositionTicks) or nameof(PlayerViewModel.ShowUpNext))
        {
            UpdateControls();
            UpdateStatus();
        }
    }

    private void OnClock(DispatcherQueueTimer sender, object args)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !IsLoaded) return;
        ViewModel.Tick();
        UpdateKeyHint();
        SetChrome(ShouldShowChrome());
    }

    private bool ShouldShowChrome()
    {
        var focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        var focusInControls = IsWithin(focused, Chrome) || IsWithin(focused, UpNext);
        return ViewModel.IsFailed || pointerPressed || seekPointerInside || HasOpenMenu || focusInControls
            || volumePointerInside || volumePopupPointerInside || dragVolume
            || pointerInside && Environment.TickCount64 - lastActivity < 3000;
    }

    private void Activity()
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        lastActivity = Environment.TickCount64;
        SetChrome(true);
    }

    private void SetChrome(bool visible, bool animate = true)
    {
        if (disposed || presentationFrozen) return;
        visible |= transitionActive || closing;
        var changed = chromeVisible != visible;
        chromeVisible = visible;
        Chrome.IsHitTestVisible = visible && !transitionActive && !closing;
        if (!animate || !CanAnimate) SettleChrome();
        else if (changed)
        {
            var visual = ElementCompositionPreview.GetElementVisual(Chrome);
            // 替换动画时不 Stop、不写旧端点；仅目标帧从当前合成器呈现值续接。
            ReleaseChromeAnimation();
            chromeAnimation = visual.Compositor.CreateScalarKeyFrameAnimation();
            chromeEasing = Motion.CreateEasing(visual.Compositor, visible ? Motion.EaseOut : Motion.EaseIn);
            chromeAnimation.InsertKeyFrame(1, visible ? 1 : 0, chromeEasing);
            chromeAnimation.Duration = visible ? Motion.Feedback : Motion.Exit;
            chromeBatch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            chromeBatch.Completed += OnChromeCompleted;
            visual.StartAnimation("Opacity", chromeAnimation);
            chromeBatch.End();
        }
        Chrome.TabFocusNavigation = Chrome.IsHitTestVisible ? KeyboardNavigationMode.Local : KeyboardNavigationMode.Once;
        if (changed) UpdateStatus();
        UpdateCursor();
    }

    private void OnChromeCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (disposed || presentationFrozen || !ReferenceEquals(sender, chromeBatch)) return;
        SettleChrome();
    }

    private void SettleChrome()
    {
        var visual = ElementCompositionPreview.GetElementVisual(Chrome);
        visual.StopAnimation("Opacity");
        ReleaseChromeAnimation();
        Chrome.Opacity = chromeVisible ? 1 : 0;
        visual.Opacity = chromeVisible ? 1 : 0;
    }

    private void ReleaseChromeAnimation()
    {
        // Visual 属于 XAML；这里只释放本播放层创建的动画、batch 与 easing。
        if (chromeBatch is not null)
        {
            chromeBatch.Completed -= OnChromeCompleted;
            chromeBatch.Dispose();
            chromeBatch = null;
        }
        chromeAnimation?.Dispose();
        chromeAnimation = null;
        chromeEasing?.Dispose();
        chromeEasing = null;
    }

    private void OnMotionChanged(bool enabled)
    {
        if (disposed || presentationFrozen) return;
        if (!enabled)
        {
            SettleChrome();
            SettleOverlays();
            SettleHint();
            SettleMenuReveal();
        }
        UpdateStateAnimations();
    }

    private void OnWindowActiveChanged(object? sender, EventArgs args)
    {
        if (disposed || presentationFrozen) return;
        if (!window.IsActive)
        {
            CloseVolume();
            SettleMenuReveal();
            SettleChrome();
            SettleOverlays();
            SettleHint();
        }
        UpdateStateAnimations();
    }

    private void UpdateCursor()
    {
        if (disposed || presentationFrozen) return;
        var hide = !transitionActive && ViewModel.CanControl && !ViewModel.IsPaused && !chromeVisible && pointerInside;
        ProtectedCursor = hide ? null : arrow;
        Surface.HideCursor(hide);
    }

    private void UpdateStatus()
    {
        if (disposed || presentationFrozen) return;
        var paused = ViewModel.IsPaused && !ViewModel.IsExternal;
        var upNext = ViewModel.ShowUpNext;
        // 逻辑关闭立即禁输入并交还焦点；退场结束才折叠。
        if (!upNext && upNextTransition.TargetVisible && XamlRoot is not null
            && IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, UpNext))
            Focus(FocusState.Programmatic);
        BigPlay.IsHitTestVisible = paused;
        UpNext.IsHitTestVisible = upNext;
        Present(bigPlayTransition, paused);
        Present(upNextTransition, upNext);
        UpdateStateAnimations();
    }

    private bool CanAnimate => IsLoaded && window.IsActive && motionObserver.AnimationsEnabled && !transitionActive && !closing;

    private void Present(PopupTransition transition, bool visible)
    {
        var animate = CanAnimate;
        // 每次进度刷新都会经过这里：目标未变且没有在途动画时不重复落终态。
        if (transition.TargetVisible == visible && (animate || !transition.IsRunning)) return;
        _ = visible ? transition.OpenAsync(animate) : transition.CloseAsync(animate);
    }

    private void SettleOverlays()
    {
        bigPlayTransition.Settle();
        upNextTransition.Settle();
        episodeTransition.Settle();
    }

    private void UpdateStateAnimations()
    {
        if (disposed || presentationFrozen) return;
        var active = IsLoaded && Visibility == Visibility.Visible && XamlRoot?.IsHostVisible == true
            && window.IsActive && !transitionActive && !closing && motionObserver.AnimationsEnabled;
        var opening = active && ViewModel.IsOpening && OpeningPanel.Visibility == Visibility.Visible;
        var buffering = active && ViewModel.IsBuffering && BufferingPill.Visibility == Visibility.Visible;
        if (opening == openingAnimationRunning && buffering == bufferingAnimationRunning) return;
        StopStateAnimations();
        openingAnimationRunning = opening;
        bufferingAnimationRunning = buffering;
        OpeningSpinner.IsActive = opening;
        if (buffering)
        {
            var dot = ElementCompositionPreview.GetElementVisual(BufferingDot);
            pulseAnimation = dot.Compositor.CreateScalarKeyFrameAnimation();
            pulseAnimation.InsertKeyFrame(0, .4f);
            pulseAnimation.InsertKeyFrame(.5f, 1);
            pulseAnimation.InsertKeyFrame(1, .4f);
            // 可见缓冲状态的指示周期，不属于有限过渡 token。
            pulseAnimation.Duration = TimeSpan.FromMilliseconds(1200);
            pulseAnimation.IterationBehavior = AnimationIterationBehavior.Forever;
            dot.StartAnimation("Opacity", pulseAnimation);
        }
        if (opening)
        {
            var ping = ElementCompositionPreview.GetElementVisual(OpeningPing);
            pingFadeAnimation = ping.Compositor.CreateScalarKeyFrameAnimation();
            pingFadeAnimation.InsertKeyFrame(0, 1);
            pingFadeAnimation.InsertKeyFrame(1, 0);
            pingFadeAnimation.Duration = TimeSpan.FromMilliseconds(1200);
            pingFadeAnimation.IterationBehavior = AnimationIterationBehavior.Forever;
            ping.StartAnimation("Opacity", pingFadeAnimation);
            ping.CenterPoint = new Vector3(22, 22, 0);
            pingAnimation = ping.Compositor.CreateVector3KeyFrameAnimation();
            pingAnimation.InsertKeyFrame(0, Vector3.One);
            pingAnimation.InsertKeyFrame(1, new Vector3(1.65f, 1.65f, 1));
            pingAnimation.Duration = TimeSpan.FromMilliseconds(1200);
            pingAnimation.IterationBehavior = AnimationIterationBehavior.Forever;
            ping.StartAnimation("Scale", pingAnimation);
        }
    }

    private void StopStateAnimations()
    {
        openingAnimationRunning = false;
        bufferingAnimationRunning = false;
        OpeningSpinner.IsActive = false;
        var dot = ElementCompositionPreview.GetElementVisual(BufferingDot);
        dot.StopAnimation("Opacity");
        dot.Opacity = 1;
        var ping = ElementCompositionPreview.GetElementVisual(OpeningPing);
        ping.StopAnimation("Opacity");
        ping.StopAnimation("Scale");
        ping.Opacity = 1;
        ping.Scale = Vector3.One;
        pulseAnimation?.Dispose();
        pulseAnimation = null;
        pingFadeAnimation?.Dispose();
        pingFadeAnimation = null;
        pingAnimation?.Dispose();
        pingAnimation = null;
    }

    private void OnPresentationChanged(object? sender, EventArgs e)
    {
        if (disposed || presentationFrozen) return;
        CloseVolume();
        HideMenus(restoreFocus: false);
        TopBar.Visibility = window.IsFullscreen ? Visibility.Visible : Visibility.Collapsed;
        FullscreenGlyph.Glyph = (string)Application.Current.Resources[window.IsFullscreen ? "IconFullscreenExit" : "IconFullscreen"];
        // 全屏、最大化这类切换直接落终态，不带着半透明的选集栏过去
        episodeTransition.Settle();
        UpdateEpisodePanel();
        UpdateViewportFrame();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    // 窗口四边留白，黑边决定实际圆角；右边有选集栏时，由选集栏自己的内边距充当间隔。
    private void UpdateViewportFrame()
    {
        var framed = !window.IsFullscreen;
        VideoViewport.Margin = framed ? new Thickness(12, 12, EpisodePanelVisible ? 0 : 12, 12) : new Thickness(0);
        Surface.SetMaxCornerRadius(framed ? 12 : 0);
        UpdateCornerRadiusReferences();
        UpdateViewportClip();
    }

    private void UpdateCornerRadiusReferences()
    {
        if (disposed || presentationFrozen) return;
        if (window.IsFullscreen || !ViewModel.HasEpisodes)
        {
            Surface.SetCornerRadiusReferenceWidths(0, 0);
            return;
        }
        // 从不随选集开关变化的 Root 求两种宽度，避免用当前宽度推算时混入上一轮布局。
        var expanded = Math.Max(0, Root.ActualWidth - 12 - EpisodePanel.Width
            - EpisodePanel.Margin.Left - EpisodePanel.Margin.Right);
        var collapsed = Math.Max(0, Root.ActualWidth - 24);
        Surface.SetCornerRadiusReferenceWidths(expanded, collapsed);
    }

    private void OnEffectiveCornerRadiusChanged(object? sender, EventArgs args) => UpdateViewportClip();

    private void UpdateViewportClip()
    {
        if (disposed) return;
        var radius = presentationFrozen ? (window.IsFullscreen ? 0 : 12) : Surface.EffectiveCornerRadius;
        VideoViewport.CornerRadius = new CornerRadius(radius);
        var visual = ElementCompositionPreview.GetElementVisual(VideoViewport);
        if (viewportClipGeometry is null)
        {
            viewportClipGeometry = visual.Compositor.CreateRoundedRectangleGeometry();
            viewportClip = visual.Compositor.CreateGeometricClip(viewportClipGeometry);
            visual.Clip = viewportClip;
        }
        // 只约束界面绘制的黑底、渐变、弹幕与状态层；视频矩形本身已经避开四角。
        viewportClipGeometry.CornerRadius = new Vector2((float)radius);
        viewportClipGeometry.Size = new Vector2((float)VideoViewport.ActualWidth, (float)VideoViewport.ActualHeight);
    }

#if MAMBO_DIAGNOSTICS
    private void TrackCommand(Task command) => lastCommand = command;
#else
    private static void TrackCommand(Task command) => _ = command;
#endif

    private static bool IsWithin(DependencyObject? element, DependencyObject parent)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, parent)) return true;
        return false;
    }
}
