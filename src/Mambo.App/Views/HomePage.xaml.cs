using System.ComponentModel;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Mambo.App.Views.Controls;
using Mambo.Core.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Mambo.App.Views;

/// <summary>
/// 首页状态依次判断：恢复中空白 → 恢复失败 → 未登录引导 → 全部加载中骨架屏 → 媒体库失败 → 内容。
/// </summary>
public sealed partial class HomePage : UserControl, INavigablePage, IDisposable
{
    private readonly ShellViewModel shell;
    private readonly ISessionService session;
    private readonly ILibraryService library;
    private readonly Navigator navigator;
    private readonly TitleBarService titleBar;
    private readonly BrowseTransitionCoordinator transitions;
    private readonly Dictionary<UIElement, RailViewModel> preparedRails = [];
    private bool railsQueued;
    private NavEntry? owner;
    private HomeViewModel? content;
    private bool active;
    private bool covered;
    private bool stateQueued;
    private bool disposed;
    private Microsoft.UI.Composition.CompositionPropertySet? scrollProperties;
    private IDisposable? scrollRestore;
    private SmoothWheelScroller? wheelScroller;

    public HomePage(ShellViewModel shell, ISessionService session, ILibraryService library, Navigator navigator,
        TitleBarService titleBar, WindowContext window, BrowseTransitionCoordinator transitions)
    {
        ArgumentNullException.ThrowIfNull(window);
        this.shell = shell;
        this.session = session;
        this.library = library;
        this.navigator = navigator;
        this.titleBar = titleBar;
        this.transitions = transitions;
        InitializeComponent();
        try
        {
            Hero.Initialize(window, transitions);
            shell.PropertyChanged += OnShellPropertyChanged;
            SizeChanged += OnSizeChanged;
            Loaded += OnLoaded;
            wheelScroller = new SmoothWheelScroller(Scroller);
            ApplyState();
        }
        catch
        {
            try { Dispose(); }
            catch (Exception) { }
            throw;
        }
    }

    public void OnNavigatedTo(NavEntry entry, NavigationMode mode, bool created)
    {
        ArgumentNullException.ThrowIfNull(entry);
        active = true;
        owner = entry;
        Hero.SetOwner(entry);
        UpdateHeroVisibility();
        UpdateHeroHeight();
        Hero.SetPageActive(!covered);
        UpdateRailActivity();
        UpdateDots();
        if (created) scrollRestore = ScrollState.Restore(Scroller, entry.VerticalOffset);
    }

    public void OnNavigatedFrom(NavEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        active = false;
        owner = null;
        scrollRestore?.Dispose();
        scrollRestore = null;
        wheelScroller?.Stop();
        entry.VerticalOffset = Scroller.VerticalOffset;
        Hero.SetPageActive(false);
        UpdateRailActivity();
        titleBar.Hide(Hero.Dots);
    }

    public void Refresh() => _ = content?.RefreshAsync();
    internal bool HasFirstContent => content is { HasContent: true } &&
        (content.ContinueWatching.HasItems || content.LatestRails.Any(rail => rail.HasItems));
    internal Task PendingPresentation => Hero.PendingTransition;
    internal HeroCarousel Carousel => Hero;
#if MAMBO_DIAGNOSTICS
    internal SmoothWheelScroller Wheel => wheelScroller!;
#endif

    /// <summary>播放器覆盖首页时暂停轮播；返回后仍按导航活动状态决定是否恢复。</summary>
    public void SetCovered(bool value)
    {
        covered = value;
        Hero.SetPageActive(active && !covered);
        if (covered) wheelScroller?.Stop();
        UpdateRailActivity();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        shell.PropertyChanged -= OnShellPropertyChanged;
        SizeChanged -= OnSizeChanged;
        Loaded -= OnLoaded;
        wheelScroller?.Dispose();
        wheelScroller = null;
        try { scrollRestore?.Dispose(); }
        finally
        {
            try { titleBar.Hide(Hero.Dots); }
            finally
            {
                try { DisposeContent(); }
                finally
                {
                    try { ContinueRail?.Dispose(); }
                    finally { Hero.Dispose(); }
                }
            }
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(ShellViewModel.State) or nameof(ShellViewModel.IsLoggedIn)) || disposed || stateQueued) return;
        // 同一账号通知随后可能清掉此页；合并到下一次调度，避免旧页先创建又立即销毁内容。
        stateQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            stateQueued = false;
            if (!disposed) ApplyState();
        })) stateQueued = false;
    }

    private void ShowState(UIElement? element, string name, bool show)
    {
        if (show) (element ?? FindName(name).As<UIElement>()).Visibility = Visibility.Visible;
        else if (element is not null) element.Visibility = Visibility.Collapsed;
    }

    private void ApplyState()
    {
        var state = shell.State;
        var showContent = shell.IsLoggedIn && state != SessionState.Unreachable;
        ShowState(Onboarding, nameof(Onboarding), state == SessionState.LoggedOut);
        ShowState(Unreachable, nameof(Unreachable), state == SessionState.Unreachable);
        Scroller.Visibility = showContent ? Visibility.Visible : Visibility.Collapsed;
        if (showContent && content is null)
        {
            content = new HomeViewModel(library, navigator);
            content.PropertyChanged += OnContentPropertyChanged;
            content.SlidesChanged += OnSlidesChanged;
            (ContinueRail ?? FindName(nameof(ContinueRail)).As<CardRail>()).Rail = content.ContinueWatching;
            RailList.ItemsSource = content.LatestRails;
            OnSlidesChanged(null, EventArgs.Empty);
        }
        else if (!shell.IsLoggedIn)
        {
            DisposeContent();
        }
        ApplyContentState();
        UpdateDots();
    }

    private void DisposeContent()
    {
        if (content is null) return;
        content.PropertyChanged -= OnContentPropertyChanged;
        content.SlidesChanged -= OnSlidesChanged;
        if (ContinueRail is not null) ContinueRail.Rail = null;
        RailList.ItemsSource = null;
        preparedRails.Clear();
        content.Dispose();
        content = null;
        Hero.SetSlides([]);
    }

    private void OnRailPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (content is null) return;
        preparedRails[args.Element] = content.LatestRails[args.Index];
        QueueRailLoads();
    }

    private void OnRailClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (preparedRails.Remove(args.Element, out var rail)) rail.Deactivate();
    }

    private void UpdateRailActivity()
    {
        if (active && !covered) QueueRailLoads();
        else foreach (var rail in preparedRails.Values) rail.Deactivate();
    }

    private void QueueRailLoads()
    {
        if (railsQueued || !active || covered || disposed || preparedRails.Count == 0) return;
        // ElementPrepared 发生在布局中。等布局结束只观察仍在实现窗口内的行，避免缓存同步回填造成重入。
        railsQueued = DispatcherQueue.TryEnqueue(() =>
        {
            railsQueued = false;
            if (!active || covered || disposed) return;
            foreach (var rail in preparedRails.Values) rail.Activate();
        });
    }

    private void OnContentPropertyChanged(object? sender, PropertyChangedEventArgs e) => ApplyContentState();

    private void ApplyContentState()
    {
        var loading = content?.IsLoading ?? false;
        var failed = content?.HasError ?? false;
        UpdateHeroVisibility();
        ShowState(LoadFailed, nameof(LoadFailed), failed);
        ContentPanel.Visibility = loading || content?.HasContent == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSlidesChanged(object? sender, EventArgs e)
    {
        Hero.SetSlides(content?.Slides ?? []);
        UpdateHeroVisibility();
        UpdateDots();
    }

    private void UpdateHeroVisibility()
    {
        Hero.Visibility = Hero.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var pending = Hero.Count == 0 && content?.IsHeroLoading == true;
        ShowState(HeroSkeleton, nameof(HeroSkeleton), pending);
        var showStage = pending || Hero.Count > 0;
        HeroStage.Visibility = showStage ? Visibility.Visible : Visibility.Collapsed;
        ContentPanel.Padding = new Thickness(0, showStage ? 0 : 20, 0, ContentPanel.Padding.Bottom);
    }

    private void UpdateDots()
    {
        if (active && content is not null && Hero.Count >= 2 && Scroller.Visibility == Visibility.Visible) titleBar.Show(Hero.Dots);
        else titleBar.Hide(Hero.Dots);
    }

    private void UpdateHeroHeight()
    {
        HeroStage.Height = HeroArt.Height(XamlRoot?.Size.Height ?? ActualHeight, ActualWidth);
        UpdateHeroFraction();
        UpdateBackdropGeometry();
    }

    private void OnScrollViewChanged(ScrollView sender, object args)
    {
        UpdateHeroFraction();
        if (scrollProperties is null || sender.State == ScrollingInteractionState.Idle) UpdateBackdropGeometry();
    }

    private void UpdateHeroFraction()
    {
        var height = HeroStage.Height;
        if (height > 0) Hero.SetVisibleFraction(1 - Scroller.VerticalOffset / height);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateHeroHeight();
    private void OnLoaded(object sender, RoutedEventArgs e) => UpdateHeroHeight();
    private void UpdateBackdropGeometry()
    {
        if (!active || owner is null || disposed) return;
        // 缓存页重新显示时不一定再触发 ViewChanged。静止时直接按保留的偏移定位，
        // 开始滚动后再让合成器逐帧跟随 ScrollView。
        if (Scroller.State == ScrollingInteractionState.Idle || Scroller.ScrollPresenter is null) scrollProperties = null;
        else scrollProperties ??= Scroller.ExpressionAnimationSources;
        transitions.UpdateBackdropGeometry(owner, Scroller.VerticalOffset, ActualWidth, HeroStage.Height + HeroArt.FadeExtent, scrollProperties);
    }

    /// <summary>引导标题按内容宽度（去掉左右各 40 的留白）定字号。</summary>
    private void OnOnboardingSizeChanged(object sender, SizeChangedEventArgs e) => OnboardingTitle.Fit(e.NewSize.Width - 80);

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e) => navigator.Navigate(Route.Settings);
    private void OnReloadClick(object sender, RoutedEventArgs e) => content?.Retry();

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        try { await session.RestoreAsync(); }
        catch (AppException) { }
        catch (OperationCanceledException) { }
    }
}
