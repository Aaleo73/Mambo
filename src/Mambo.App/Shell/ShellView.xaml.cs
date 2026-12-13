using System.Numerics;
using System.ComponentModel;
using Mambo.App.Images;
using Mambo.App.ViewModels;
using Mambo.App.Views;
using Mambo.App.Themes;
using Mambo.Core.Contracts;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using WinRT;

namespace Mambo.App.Shell;

/// <summary>外壳：40px 标题栏、208px 侧栏、内容区（PageHost）以及通知、对话框覆盖层。</summary>
public sealed partial class ShellView : UserControl, IBackInterceptor, IDialogPresenter, IDisposable
{
    private readonly Navigator navigator;
    private readonly IPlaybackService playback;
    private readonly ISettingsService settings;
    private readonly IBulletChatService bulletChat;
    private readonly WindowContext window;
    private readonly BrowseTransitionCoordinator transitions;
    private readonly WindowMotionObserver motionObserver;
    private readonly PageInputScope browseInput;
    private readonly ToastService toasts;
    private readonly ToastHost toastHost;
    private readonly DialogService dialogs;
    private DetailViewModel? titledDetail;
    private Control? previousFocus;
    private UIElement? pageCenterContent;
    private int titleVersion;
    private string playerTitle = "";
    private PlayerOverlay? retiringPlayer;
    private double retiringPanelWidth;
    private PlayerOverlay? player;
    private IPlaybackSession? startingSession;
    private IPlaybackSession? observedSession;
    private long playbackAccountGeneration;
    private bool externalPlaybackAnnounced;
    private Task pendingPreferenceSaves = Task.CompletedTask;
    private int playerPresentationVersion;
    private readonly PlayerModeTransition modeTransition;
    private readonly PopupTransition titleTransition;
    private readonly PopupTransition centerContentTransition;
    private readonly PopupTransition forwardButtonTransition;
    private readonly PopupTransition episodesButtonTransition;
    private bool browseCovered;
    private bool playerFacing;
    private bool presentationPending;
    private bool? displayedEpisodeCollapse;
    private readonly RectangleClip wellClip;
    private bool disposed;

    public ShellView(ShellViewModel viewModel, Navigator navigator, ToastService toasts, DialogService dialogs, Func<Route, FrameworkElement> pageFactory,
        IPlaybackService playback, WindowContext window, BrowseTransitionCoordinator transitions, ISettingsService settings, IBulletChatService bulletChat,
        Action<Exception>? reportPageFailure = null)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        ViewModel = viewModel;
        this.navigator = navigator;
        this.playback = playback;
        this.settings = settings;
        this.bulletChat = bulletChat;
        this.window = window;
        this.transitions = transitions;
        this.toasts = toasts;
        this.dialogs = dialogs;
        InitializeComponent();
        modeTransition = new PlayerModeTransition(BrowseFace, PlayerSlot, CenterArea);
        modeTransition.FacingChanged += OnFacingChanged;
        titleTransition = new PopupTransition(TitleLabel, rise: 6);
        centerContentTransition = new PopupTransition(CenterContent, rise: -6);
        CenterContent.IsHitTestVisible = false;
        forwardButtonTransition = new PopupTransition(ForwardButton, rise: 0);
        forwardButtonTransition.Settle(true);
        episodesButtonTransition = new PopupTransition(EpisodesButton, rise: 0);
        browseInput = new PageInputScope(BrowseFace, transitions.ReportFailure);
        transitions.Attach(HeroBackdrop);
        motionObserver = new WindowMotionObserver(window, DispatcherQueue, OnAnimationsChanged);
        Sidebar = new SidebarView(viewModel, navigator);
        SidebarSlot.Child = Sidebar;
        toastHost = new ToastHost(toasts, window);
        OverlayLayer.Children.Add(toastHost);
        dialogs.Attach(this);
        Pages.Initialize(pageFactory, navigator, transitions, reportPageFailure);
        Pages.ParkFocus = () => Sidebar.FocusNavigation();
        navigator.Navigated += OnNavigated;
        viewModel.AccountChanged += OnAccountChanged;
        playback.SessionStarted += OnSessionStarted;
        playback.SessionEnded += OnSessionEnded;
        playback.EntrySkipped += OnEntrySkipped;
        window.PresentationChanged += OnPresentationChanged;
        window.ActiveChanged += OnWindowActiveChanged;
        // 用合成器的原生圆角矩形，避免整个浏览内容在滚动期间经过几何蒙版。
        var contentVisual = ElementCompositionPreview.GetElementVisual(WellContent);
        wellClip = contentVisual.Compositor.CreateRectangleClip();
        wellClip.TopLeftRadius = wellClip.TopRightRadius = new Vector2(11);
        contentVisual.Clip = wellClip;
        WellContent.SizeChanged += OnWellContentSizeChanged;
        TitleBar.SizeChanged += OnTitleBarSizeChanged;
        Root.SizeChanged += OnRootSizeChanged;
        NavButtons.SizeChanged += (_, _) => TitleBarLayoutChanged?.Invoke(this, EventArgs.Empty);
        CenterContent.SizeChanged += (_, _) => TitleBarLayoutChanged?.Invoke(this, EventArgs.Empty);
        EpisodesButton.SizeChanged += (_, _) => TitleBarLayoutChanged?.Invoke(this, EventArgs.Empty);
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        AddHandler(KeyDownEvent, new KeyEventHandler(OnKeyDown), true);
        InitializeShortcuts();
        // 恢复账号时由 OnAccountChanged 直接打开缓存首页。无凭据时才需要补上登录引导。
        if (navigator.Current.Route.Kind == PageKind.Home && viewModel.State == SessionState.Restoring && !viewModel.IsLoggedIn)
            viewModel.PropertyChanged += OnInitialSessionChanged;
        else
            ShowInitialPage();
        Loaded += (_, _) => { if (!CanHandle) Sidebar.FocusNavigation(); };
        if (playback.Current is { } current) ObserveSession(current);
    }

    public ShellViewModel ViewModel { get; }
#if MAMBO_DIAGNOSTICS
    internal DialogHost? CreatedDialog => Dialogs;
#endif

    Task<bool> IDialogPresenter.PresentAsync(ConfirmRequest request)
    {
        if (disposed) return Task.FromResult(false);
        var host = Dialogs ?? FindName(nameof(Dialogs)).As<DialogHost>();
        host.Initialize(window);
        return host.PresentAsync(request);
    }

    public SidebarView Sidebar { get; }
    public PageHost PageHost => Pages;
    public FrameworkElement TitleBarElement => TitleBar;
    public FrameworkElement MaximizeElement => MaximizeButton;
    internal PlayerOverlay? ActivePlayer => player;
    internal bool IsPictureInPicture => window.IsPictureInPicture;
    internal Button BackNavButton => BackButton;
    internal Button ForwardNavButton => ForwardButton;
    internal Button EpisodesToggle => EpisodesButton;
    internal PlayerOverlay? RetiringPlayer => retiringPlayer;
    internal double FoldProgress => modeTransition.Progress;
    internal bool IsPlayerFacing => playerFacing;
    internal Task PendingPresentation { get; private set; } = Task.CompletedTask;
    internal bool IsTransitioning => presentationPending || modeTransition.IsRunning;
    internal bool IsTitleTransitioning => titleTransition.IsRunning || centerContentTransition.IsRunning;
    internal bool LastPlayerFocusRestoreSucceeded { get; private set; }
    internal bool LastPlayerFocusRestoredWithinShell { get; private set; }
    public bool CanHandle => browseCovered;
    public IEnumerable<FrameworkElement> PassthroughElements
    {
        get
        {
            yield return NavButtons;
            if (EpisodesButton.Visibility == Visibility.Visible && EpisodesButton.IsHitTestVisible) yield return EpisodesButton;
            yield return MinimizeButton;
            yield return CloseButton;
            if (CenterContent.IsHitTestVisible) yield return CenterContent;
        }
    }

    public event EventHandler? TitleBarLayoutChanged;
    public event EventHandler? MinimizeRequested;
    public event EventHandler? CloseRequested;

    public void SetLiveResize(bool active) => player?.SetLiveResize(active);

    /// <summary>系统材质尚未连接或不可用时，底层实色仍随 XAML 主题变化。</summary>
    internal void SetSystemBackdropAvailable(bool available)
    {
        if (disposed) return;
        BackdropFallback.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
    }

    internal bool IsBackdropFallbackVisible => BackdropFallback.Visibility == Visibility.Visible;

    public bool TryHandleBack()
    {
        if (player is { } active) { _ = active.CloseAsync(); return true; }
        if (startingSession is not { } pending) return browseCovered;
        _ = ClosePendingSessionAsync(pending);
        return true;
    }

    private async Task ClosePendingSessionAsync(IPlaybackSession session)
    {
        try
        {
            await pendingPreferenceSaves;
            await session.CloseAsync();
        }
        catch (AppException error) { toasts.Show(ToastKind.Error, error.Error.Message); }
        catch (OperationCanceledException) { }
    }

    internal async Task FlushPlaybackPreferencesAsync()
    {
        Task pending;
        PlayerOverlay? active;
        do
        {
            pending = pendingPreferenceSaves;
            active = player;
            await pending;
            if (active is not null) await active.FlushPreferencesAsync();
        } while (!ReferenceEquals(pending, pendingPreferenceSaves) || !ReferenceEquals(active, player));
    }

    public void Dispose()
    {
        if (disposed) return;
        modeTransition.RequestTarget(false);
        ParkPlayerFocus();
        disposed = true;
        playerPresentationVersion++;
        startingSession = null;
        StopObservingSession();
        modeTransition.FacingChanged -= OnFacingChanged;
        modeTransition.Dispose();
        titleTransition.Dispose();
        centerContentTransition.Dispose();
        CenterContent.Content = pageCenterContent = null;
        forwardButtonTransition.Dispose();
        episodesButtonTransition.Dispose();
        presentationPending = false;
        browseCovered = false;
        PlayerSlot.Visibility = Visibility.Collapsed;
        Root.SizeChanged -= OnRootSizeChanged;
        TitleBar.SizeChanged -= OnTitleBarSizeChanged;
        Bindings.StopTracking();
        motionObserver.Dispose();
        playback.SessionStarted -= OnSessionStarted;
        playback.SessionEnded -= OnSessionEnded;
        playback.EntrySkipped -= OnEntrySkipped;
        window.PresentationChanged -= OnPresentationChanged;
        window.ActiveChanged -= OnWindowActiveChanged;
        navigator.Navigated -= OnNavigated;
        ViewModel.AccountChanged -= OnAccountChanged;
        ViewModel.PropertyChanged -= OnInitialSessionChanged;
        DetachPageTitle();
        if (player is { } active)
        {
            PreservePreferences(active.PendingPreferenceSave);
            active.TitleChanged -= OnPlayerTitleChanged;
            active.LayoutChanged -= OnPlayerLayoutChanged;
            active.Dispose();
        }
        player = null;
        ReleaseRetiringPlayer();
        browseInput.Dispose();
        PlayerContent.Children.Clear();
        if (ReferenceEquals(navigator.BackInterceptor, this)) navigator.BackInterceptor = null;
        navigator.ForwardBlocked = false;
        Dialogs?.Dispose();
        toastHost.Dispose();
        Sidebar.Dispose();
        Pages.Dispose();
        transitions.Dispose();
        WellContent.SizeChanged -= OnWellContentSizeChanged;
        ElementCompositionPreview.GetElementVisual(WellContent).Clip = null;
        wellClip.Dispose();
    }

    private void OnAnimationsChanged(bool enabled)
    {
        if (disposed || enabled) return;
        Pages.SettleTransition();
        transitions.SettleBackdrop();
        SettlePlayerPresentation();
        Motion.SettleDescendants(this);
    }

    private void OnSessionStarted(object? sender, PlaybackSessionEventArgs e) => ObserveSession(e.Session);

    private void ObserveSession(IPlaybackSession session)
    {
        if (disposed || ReferenceEquals(observedSession, session)) return;
        StopObservingSession();
        observedSession = session;
        playbackAccountGeneration = toasts.AccountGeneration;
        externalPlaybackAnnounced = false;
        session.SnapshotChanged += OnPlaybackSnapshotChanged;
        OnPlaybackSnapshotChanged(session, EventArgs.Empty);
    }

    private void StopObservingSession()
    {
        if (observedSession is { } session) session.SnapshotChanged -= OnPlaybackSnapshotChanged;
        observedSession = null;
    }

    private void OnPlaybackSnapshotChanged(object? sender, EventArgs e)
    {
        if (disposed || observedSession is not { } session || !ReferenceEquals(playback.Current, session)) return;
        var snapshot = session.Snapshot;
        if (snapshot.Phase is PlayerPhase.Closing or PlayerPhase.Closed) return;
        if (snapshot.EngineKind != EngineKind.External)
        {
            // 指纹复验失败时后端可能回退到内置引擎，以实际会话类型决定是否展示播放层。
            ShowPlayer(session);
            return;
        }
        if (player is not null || startingSession is not null) HidePlayer();
        if (!externalPlaybackAnnounced && snapshot.Phase == PlayerPhase.Playing)
        {
            externalPlaybackAnnounced = true;
            toasts.Show(ToastKind.Info, "已交给外置 MPV 播放");
        }
    }
    // UI 事件适配器：意外的初始化异常继续交给 XAML 的未处理异常通道，不能变成未观察 Task。
    private async void ShowPlayer(IPlaybackSession session)
    {
        if (disposed || session.Snapshot.EngineKind == EngineKind.External ||
            ReferenceEquals(player?.Session, session) || ReferenceEquals(startingSession, session)) return;
        await (PendingPresentation = ShowPlayerAsync(session));
    }
    private async Task ShowPlayerAsync(IPlaybackSession session)
    {
        var version = ++playerPresentationVersion;
        modeTransition.RequestTarget(true);
        presentationPending = true;
        RetireActivePlayer();
        startingSession = session;
        Pages.SettleTransition();
        transitions.SettleBackdrop();
        if (!browseCovered)
        {
            browseCovered = true;
            previousFocus = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as Control;
            LastPlayerFocusRestoreSucceeded = false;
            LastPlayerFocusRestoredWithinShell = false;
        }
        if (XamlRoot is { } root && PageInputScope.Contains(BrowseFace, FocusManager.GetFocusedElement(root) as DependencyObject))
            MinimizeButton.Focus(FocusState.Programmatic);
        (Pages.CurrentPage as HomePage)?.SetCovered(true);
        UpdateTitleCenter(animate: false);
        Motion.SetEntranceSuppressed(BrowseFace, true);
        Motion.SetActive(BrowseFace, false);
        browseInput.SetEnabled(false);
        navigator.BackInterceptor = this;
        navigator.ForwardBlocked = true;
        // 新会话必须读到已经提交的布局偏好；等待期间保留导航锁和无活动资源的旧面。
        await pendingPreferenceSaves;
        if (disposed || version != playerPresentationVersion || !ReferenceEquals(playback.Current, session)) return;
        startingSession = null;
        ReleaseRetiringPlayer();
        var launchHint = PlaybackLauncher.ConsumeHint(session);
        var current = new PlayerOverlay(session, window, toasts, settings, bulletChat, launchHint);
        player = current;
        current.SetTransitionActive(true);
        current.TitleChanged += OnPlayerTitleChanged;
        current.LayoutChanged += OnPlayerLayoutChanged;
        PlayerContent.Children.Add(current);
        PlayerSlot.Visibility = Visibility.Visible;
        OnPlayerTitleChanged(null, EventArgs.Empty);
        UpdatePresentationLayout();
        await modeTransition.PlayAsync(true, animate: true);
        if (disposed || version != playerPresentationVersion || !ReferenceEquals(player, current) ||
            !ReferenceEquals(playback.Current, session)) return;
        current.SetTransitionActive(false);
        current.Focus(FocusState.Programmatic);
        UpdateTitleAlignment();
        presentationPending = false;
    }

    private void OnPlayerTitleChanged(object? sender, EventArgs e)
    {
        if (player is null) return;
        playerTitle = player.ViewModel.ShellTitle;
        if (playerFacing) UpdateTitleCenter();
    }

    private void OnFacingChanged(bool facing)
    {
        if (disposed) return;
        playerFacing = facing;
        // 播放模式切换由父层 CenterArea 在时钟中点交接，子层直接落位。
        UpdateTitleCenter(animate: false);
        UpdateNavigationButtons();
        UpdateTitleAlignment();
    }

    private void OnSessionEnded(object? sender, PlaybackSessionEventArgs e)
    {
        // 替换时旧会话先结束，然后才会通知新会话启动。
        var observed = ReferenceEquals(observedSession, e.Session);
        if (!observed && !ReferenceEquals(player?.Session, e.Session) && !ReferenceEquals(startingSession, e.Session)) return;
        if (observed) StopObservingSession();
        if (ReferenceEquals(player?.Session, e.Session) || ReferenceEquals(startingSession, e.Session)) HidePlayer();
        if (e.Session.Snapshot.Error is { Kind: AppErrorKind.Persistence })
            toasts.Show(ToastKind.Warning, "部分播放进度可能未同步，请检查本地存储。", duration: TimeSpan.FromSeconds(8));
        else if (e.EndReason == PlaybackEndReason.SeasonEnded)
            toasts.Show(ToastKind.Info, "本季已播放完", duration: TimeSpan.FromSeconds(6));
        else if (e.EndReason == PlaybackEndReason.Failed && e.Session.Snapshot.EngineKind == EngineKind.External)
        {
            var snapshot = e.Session.Snapshot;
            var retry = snapshot.Entry;
            toasts.ShowPlaybackError(playbackAccountGeneration, snapshot.Error?.Message ?? "外置 MPV 播放中断，请重试。",
                retry is null ? null :
                    () => _ = new PlaybackLauncher(playback, dialogs, toasts).PlayAsync(retry.ItemId, snapshot.PositionTicks, versionKey: retry.VersionKey));
        }
        else if (e.EndReason == PlaybackEndReason.Failed)
            toasts.Show(ToastKind.Warning, "播放意外中断，请重试。", duration: TimeSpan.FromSeconds(8));
    }

    private void OnEntrySkipped(object? sender, PlaybackEntrySkippedEventArgs e) =>
        toasts.Show(ToastKind.Warning, "有一集无法加入连播，已跳过", duration: TimeSpan.FromSeconds(6));

    private async void HidePlayer() => await (PendingPresentation = HidePlayerAsync());

    private async Task HidePlayerAsync()
    {
        if (!browseCovered) return;
        var hadPlayer = player is not null || retiringPlayer is not null;
        var version = ++playerPresentationVersion;
        modeTransition.RequestTarget(false);
        presentationPending = true;
        // 在首个 await 前移走原生表面；退场只保留已经绘制的纯 XAML。
        RetireActivePlayer();
        startingSession = null;
        UpdateTitleCenter(animate: false);
        var closing = modeTransition.PlayAsync(false, hadPlayer);
        window.ExitFullscreen();
        UpdatePresentationLayout();
        await closing;
        if (disposed || version != playerPresentationVersion) return;
        ReleaseRetiringPlayer();
        browseCovered = false;
        Motion.SetEntranceSuppressed(BrowseFace, false);
        Motion.SetActive(BrowseFace, true);
        browseInput.SetEnabled(true);
        Pages.SettleTransition();
        (Pages.CurrentPage as HomePage)?.SetCovered(false);
        UpdateTitleCenter(animate: false);
        UpdateTitleAlignment();
        if (ReferenceEquals(navigator.BackInterceptor, this)) navigator.BackInterceptor = null;
        navigator.ForwardBlocked = false;
        var restoreTarget = previousFocus;
        previousFocus = null;
        var restored = CanRestoreFocus(restoreTarget) && restoreTarget!.Focus(FocusState.Programmatic) && HasShellFocus();
        if (!restored) restored = Sidebar.FocusNavigation() && HasShellFocus();
        LastPlayerFocusRestoredWithinShell = HasShellFocus();
        LastPlayerFocusRestoreSucceeded = restored && LastPlayerFocusRestoredWithinShell;
        presentationPending = false;
    }

    private void RetireActivePlayer()
    {
        if (player is not { } old) return;
        ParkPlayerFocus();
        ReleaseRetiringPlayer();
        old.TitleChanged -= OnPlayerTitleChanged;
        old.LayoutChanged -= OnPlayerLayoutChanged;
        old.FreezeForClose();
        retiringPanelWidth = PlayerPanelWidth;
        PreservePreferences(old.PendingPreferenceSave);
        player = null;
        retiringPlayer = old;
    }

    private void ReleaseRetiringPlayer()
    {
        if (retiringPlayer is not { } old) return;
        retiringPlayer = null;
        retiringPanelWidth = 0;
        old.Dispose();
        PlayerContent.Children.Remove(old);
    }

    private void PreservePreferences(Task pending)
    {
        if (pending.IsCompletedSuccessfully) return;
        pendingPreferenceSaves = pendingPreferenceSaves.IsCompletedSuccessfully
            ? pending : Task.WhenAll(pendingPreferenceSaves, pending);
    }

    private void SettlePlayerPresentation()
    {
        modeTransition.Settle();
        if (IsTitleTransitioning) UpdateTitleCenter(animate: false);
        forwardButtonTransition.Settle();
        episodesButtonTransition.Settle();
        ReleaseRetiringPlayer();
    }

    private void ParkPlayerFocus()
    {
        if (player is null || XamlRoot is null || HasShellFocus()) return;
        // 原生视频树销毁前，焦点必须先落到仍可用的外壳控件。
        // 浏览面在翻折结束前仍禁用；标题栏按钮是这个阶段的稳定目标。
        TitleBar.Visibility = Visibility.Visible;
        Root.RowDefinitions[0].Height = (GridLength)Application.Current.Resources["TitleBarHeightGridLength"];
        TitleBar.UpdateLayout();
        MinimizeButton.Focus(FocusState.Programmatic);
    }

    // 画面卡片左右留白相等时标题本来就居中；只有选集栏展开时才需要让出右侧多出来的那一段。
    // 直接使用选集栏保留宽度，避免切换瞬间读到旧一帧的 Viewport ActualWidth 造成标题滞后跳动。
    private double PlayerPanelWidth => player is { } active
        ? active.EpisodePanelReservedWidth
        : retiringPlayer is not null ? retiringPanelWidth : 0;

    private bool CanRestoreFocus(Control? candidate) =>
        candidate is { IsLoaded: true, IsEnabled: true, IsTabStop: true }
        && ReferenceEquals(candidate.XamlRoot, XamlRoot) && IsWithinShell(candidate);

    private bool HasShellFocus() => XamlRoot is { } root
        && FocusManager.GetFocusedElement(root) is Control { IsLoaded: true, IsEnabled: true } focused
        && ReferenceEquals(focused.XamlRoot, root) && IsWithinShell(focused);

    private bool IsWithinShell(DependencyObject? candidate)
    {
        for (var current = candidate; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, PlayerSlot)) return false;
            if (current is UIElement element && element.Visibility != Visibility.Visible) return false;
            if (current is Control { IsEnabled: false }) return false;
            if (ReferenceEquals(current, this)) return true;
        }
        return false;
    }

    private void OnPresentationChanged(object? sender, EventArgs e)
    {
        if (disposed) return;
        SettlePlayerPresentation();
        UpdatePresentationLayout();
    }

    private void OnWindowActiveChanged(object? sender, EventArgs e)
    {
        if (disposed) return;
        Motion.SetActive(this, window.IsActive);
        // 失活时 PageHost 会隔离当前页输入；恢复动效标记本身不会恢复命中测试和 Tab。
        // 必须在两种激活状态下同步页面，播放器覆盖时仍由 BrowseFace 的标记保持隔离。
        Pages.SettleTransition();
        if (window.IsActive) return;
        transitions.SettleBackdrop();
        SettlePlayerPresentation();
    }

    private void UpdatePresentationLayout()
    {
        var immersive = player is not null && window.IsImmersive;
        TitleBar.Visibility = immersive ? Visibility.Collapsed : Visibility.Visible;
        Root.RowDefinitions[0].Height = immersive ? new GridLength(0) : (GridLength)Application.Current.Resources["TitleBarHeightGridLength"];
        Grid.SetRow(PlayerSlot, immersive ? 0 : 1);
        Grid.SetRowSpan(PlayerSlot, immersive ? 2 : 1);
        UpdateTitleAlignment();
    }

    private void OnPlayerLayoutChanged(object? sender, EventArgs e)
    {
        if (disposed || !playerFacing) return;
        // 与画面共用本帧的占位宽度，不再给标题叠加一次独立滑移。
        CenterArea.Margin = new Thickness(0, 0, PlayerPanelWidth, 0);
        if (UpdateEpisodesButton()) TitleBarLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (disposed) return;
        SettlePlayerPresentation();
        UpdateTitleAlignment();
    }

    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleAlignment();

    private void UpdateTitleAlignment()
    {
        if (disposed) return;
        Grid.SetColumn(CenterArea, playerFacing ? 0 : 1);
        Grid.SetColumnSpan(CenterArea, playerFacing ? 3 : 2);
        // 玩家视口是标题对齐的唯一尺寸来源，不把选集栏算入画面中心。
        CenterArea.Margin = new Thickness(0, 0, playerFacing ? PlayerPanelWidth : 0, 0);
        UpdateEpisodesButton();
        TitleBarLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateNavigationButtons()
    {
        ToolTipService.SetToolTip(BackButton, playerFacing ? PlayerShortcuts.ToolTip(PlayerAction.Dismiss, "退出播放") : "后退（Alt+←）");
        AutomationProperties.SetName(BackButton, playerFacing ? "退出播放" : "后退");
        var showForward = !playerFacing;
        ForwardButton.IsHitTestVisible = showForward;
        ForwardButton.IsTabStop = showForward;
        if (!showForward && XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), ForwardButton))
            MinimizeButton.Focus(FocusState.Programmatic);
        var animate = IsLoaded && window.IsActive && Motion.AnimationsEnabled;
        if (showForward != forwardButtonTransition.TargetVisible)
            _ = showForward ? forwardButtonTransition.OpenAsync(animate) : forwardButtonTransition.CloseAsync(animate);
    }

    private bool UpdateEpisodesButton()
    {
        bool? collapsed = playerFacing && player is { CanToggleEpisodes: true } ? player.EpisodePanelCollapsed : null;
        if (displayedEpisodeCollapse == collapsed) return false;
        displayedEpisodeCollapse = collapsed;
        var visible = collapsed.HasValue;
        if (visible)
        {
            var label = collapsed == true ? "展开选集" : "收起选集";
            ToolTipService.SetToolTip(EpisodesButton, PlayerShortcuts.ToolTip(PlayerAction.Episodes, label));
            AutomationProperties.SetName(EpisodesButton, label);
        }
        EpisodesButton.IsHitTestVisible = visible;
        var animate = IsLoaded && window.IsActive && Motion.AnimationsEnabled;
        if (visible != episodesButtonTransition.TargetVisible)
            _ = visible ? episodesButtonTransition.OpenAsync(animate) : episodesButtonTransition.CloseAsync(animate);
        // 标题两侧对称让位；多了一个按钮就多让出它的宽度
        CenterArea.Padding = new Thickness(visible ? 180 : 140, 0, visible ? 180 : 140, 0);
        return true;
    }

    private void OnEpisodesClick(object sender, RoutedEventArgs e) => player?.ToggleEpisodes();

    /// <summary>标题栏中间的可交互内容，例如首页 hero 分页点。</summary>
    public void SetCenterContent(UIElement? content)
    {
        if (disposed || ReferenceEquals(pageCenterContent, content)) return;
        pageCenterContent = content;
        if (!playerFacing) UpdateTitleCenter();
    }

    // 圆点和片名占用同一位置。旧内容退场后才换掉控件或绑定文字，反向导航可从当前帧折返。
    private async void UpdateTitleCenter(bool animate = true)
    {
        if (disposed) return;
        var version = ++titleVersion;
        var title = playerFacing ? playerTitle : titledDetail?.Title ?? "";
        var content = playerFacing || title.Length > 0 ? null : pageCenterContent;
        animate = animate && IsLoaded && window.IsActive && !window.IsImmersive && !IsTransitioning;
        if (CenterContent.Content is not null && !ReferenceEquals(CenterContent.Content, content))
        {
            SetCenterInteractive(false);
            await centerContentTransition.CloseAsync(animate);
        }
        else if (ViewModel.TitleText.Length > 0 && ViewModel.TitleText != title)
        {
            await titleTransition.CloseAsync(animate);
        }
        if (disposed || version != titleVersion) return;

        ViewModel.TitleText = title;
        if (!ReferenceEquals(CenterContent.Content, content)) CenterContent.Content = content;
        if (content is not null) _ = centerContentTransition.OpenAsync(animate);
        else if (title.Length > 0) _ = titleTransition.OpenAsync(animate);
        SetCenterInteractive(content is not null && !browseCovered);
    }

    private void SetCenterInteractive(bool active)
    {
        if (CenterContent.IsHitTestVisible == active) return;
        CenterContent.IsHitTestVisible = active;
        TitleBarLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetMaximizeVisual(bool hover, bool pressed, bool maximized)
    {
        MaximizeHover.Opacity = hover && !pressed ? 1 : 0;
        MaximizePressed.Opacity = pressed ? 1 : 0;
        MaximizeGlyph.Opacity = hover || pressed ? 1 : 0.8;
        MaximizeGlyph.Glyph = (string)Application.Current.Resources[maximized ? "CaptionRestore" : "CaptionMaximize"];
        ToolTipService.SetToolTip(MaximizeButton, maximized ? "还原" : "最大化");
    }

    private void OnInitialSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShellViewModel.State) || ViewModel.State == SessionState.Restoring) return;
        ViewModel.PropertyChanged -= OnInitialSessionChanged;
        if (ViewModel.State == SessionState.LoggedOut && navigator.Current.Route.Kind == PageKind.Home && Pages.CurrentPage is null)
            ShowInitialPage();
    }

    private void ShowInitialPage() => OnNavigated(null, new NavigatedEventArgs(null, navigator.Current, NavigationMode.New));

    private void OnNavigated(object? sender, NavigatedEventArgs e)
    {
        DetachPageTitle();
        Pages.Show(e);
        if (Pages.CurrentPage is DetailPage detail)
        {
            titledDetail = detail.ViewModel;
            titledDetail.PropertyChanged += OnDetailTitleChanged;
        }
        if (!playerFacing) UpdateTitleCenter(animate: e.Mode != NavigationMode.Reset);
    }

    private void OnDetailTitleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!playerFacing && e.PropertyName == nameof(DetailViewModel.Title)) UpdateTitleCenter();
    }

    private void DetachPageTitle()
    {
        if (titledDetail is not null) titledDetail.PropertyChanged -= OnDetailTitleChanged;
        titledDetail = null;
    }

    private void OnAccountChanged(object? sender, EventArgs e)
    {
        ViewModel.PropertyChanged -= OnInitialSessionChanged;
        SettlePlayerPresentation();
        toasts.ResetAccount();
        PlaybackLauncher.ResetForAccount();
        ImageLoader.Current?.ClearDecodedCache();
        DetachPageTitle();
        var keep = navigator.Current.Route.Kind == PageKind.Settings ? Route.Settings : Route.Home;
        Pages.Clear();
        navigator.Reset(keep);
    }

    private void InitializeShortcuts()
    {
        AddShortcut(VirtualKey.F, VirtualKeyModifiers.Control, Sidebar.FocusSearch);
        AddShortcut((VirtualKey)191, VirtualKeyModifiers.None, Sidebar.FocusSearch, () => !IsTextInputFocused());
        AddShortcut(VirtualKey.Divide, VirtualKeyModifiers.None, Sidebar.FocusSearch, () => !IsTextInputFocused());
        AddShortcut((VirtualKey)188, VirtualKeyModifiers.Control, () => navigator.Navigate(Route.Settings));
        AddShortcut(VirtualKey.F5, VirtualKeyModifiers.None, Pages.RefreshCurrent);
        AddShortcut(VirtualKey.R, VirtualKeyModifiers.Control, Pages.RefreshCurrent);
        for (var index = 0; index < 9; index++)
        {
            var libraryIndex = index;
            AddShortcut((VirtualKey)((int)VirtualKey.Number1 + index), VirtualKeyModifiers.Control, () =>
            {
                if (libraryIndex < ViewModel.Libraries.Count) navigator.Navigate(Route.Library(ViewModel.Libraries[libraryIndex].Id));
            });
        }
    }

    private void AddShortcut(VirtualKey key, VirtualKeyModifiers modifiers, Action action, Func<bool>? canHandle = null)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, e) =>
        {
            if (CanHandle || dialogs.IsOpen || canHandle?.Invoke() == false) return;
            action();
            e.Handled = true;
        };
        KeyboardAccelerators.Add(accelerator);
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => navigator.GoBack();
    private void OnForwardClick(object sender, RoutedEventArgs e) => navigator.GoForward();
    private void OnMinimizeClick(object sender, RoutedEventArgs e) => MinimizeRequested?.Invoke(this, EventArgs.Empty);
    private void OnMaximizeClick(object sender, RoutedEventArgs e) => window.ToggleMaximize();
    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled || dialogs.IsOpen) return;
        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsXButton1Pressed) { navigator.GoBack(); e.Handled = true; }
        else if (properties.IsXButton2Pressed) { navigator.GoForward(); e.Handled = true; }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || dialogs.IsOpen) return;
        var alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (player is not null)
        {
            // 标题栏等播放层之外的控件也可能持有焦点；只转交尚未处理的按键，避免重复跳转。
            var control = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            e.Handled = player.HandleKey(e.Key, alt, control, e.KeyStatus.WasKeyDown);
            return;
        }
        if (startingSession is not null && e.Key == VirtualKey.Escape)
        {
            e.Handled = TryHandleBack();
            return;
        }
        if (alt && e.Key == VirtualKey.Left) { navigator.GoBack(); e.Handled = true; }
        else if (alt && e.Key == VirtualKey.Right) { navigator.GoForward(); e.Handled = true; }
        else if (e.Key == VirtualKey.Escape && !e.Handled && !IsTextInputFocused()) { e.Handled = navigator.GoBack(); }
    }

    private bool IsTextInputFocused() =>
        XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is TextBox or PasswordBox or AutoSuggestBox;

    private void OnWellContentSizeChanged(object sender, SizeChangedEventArgs args)
    {
        wellClip.Right = (float)args.NewSize.Width;
        wellClip.Bottom = (float)args.NewSize.Height;
    }
}
