using System.Collections.Specialized;
using System.Numerics;
using System.Text;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Mambo.App.Views.Controls;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.ViewManagement;
using WinRT;

namespace Mambo.App.Shell;

public sealed partial class SidebarView : UserControl, IMotionParticipant, IDisposable
{
    private const double PillInsetX = 4;
    private const double PillWidth = 3;
    private const double PillHeight = 16;
    private const float CollapsedPillScale = 0.25f;

    private readonly Navigator navigator;
    private readonly SmoothWheelScroller smoothScroll;
    private readonly AccessibilitySettings accessibility = new();
    private readonly Visual glideFillVisual;
    private readonly Visual glidePillVisual;
    private readonly Visual hoverVisual;
    private RadioButton? activeItem;
    private RadioButton? hoveredItem;
    private CompositionScopedBatch? glideBatch;
    private bool gliding;
    private bool hoverVisible;
    private bool syncQueued;
    private bool syncQueuedAnimate;
    private bool highContrast;
    private bool disposed;

    public SidebarView(ShellViewModel viewModel, Navigator navigator)
    {
        ViewModel = viewModel;
        this.navigator = navigator;
        InitializeComponent();

        ElementCompositionPreview.SetIsTranslationEnabled(GlideFill, true);
        ElementCompositionPreview.SetIsTranslationEnabled(GlidePill, true);
        ElementCompositionPreview.SetIsTranslationEnabled(NavHoverHighlight, true);
        glideFillVisual = ElementCompositionPreview.GetElementVisual(GlideFill);
        glidePillVisual = ElementCompositionPreview.GetElementVisual(GlidePill);
        hoverVisual = ElementCompositionPreview.GetElementVisual(NavHoverHighlight);
        glidePillVisual.CenterPoint = new Vector3((float)(PillWidth / 2), (float)(PillHeight / 2), 0);
        glideFillVisual.Opacity = 0;
        glidePillVisual.Opacity = 0;
        hoverVisual.Opacity = 0;

        highContrast = accessibility.HighContrast;
        smoothScroll = new SmoothWheelScroller(NavScroller);

        navigator.Navigated += OnNavigated;
        ViewModel.Libraries.CollectionChanged += OnLibrariesChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        ActualThemeChanged += OnActualThemeChanged;
    }

    public ShellViewModel ViewModel { get; }

    public void FocusSearch()
    {
        if (!SearchBox.IsEnabled) return;
        SearchBox.Focus(FocusState.Keyboard);
        SearchBox.SelectAll();
    }

    /// <summary>NFKC 规范化并去掉标点和符号后至少剩 1 个字符才搜索。</summary>
    public static bool IsSearchable(string text) =>
        (text ?? "").Normalize(NormalizationForm.FormKC).Any(c => char.IsLetterOrDigit(c));

    /// <summary>媒体库图标的路径数据；键来自 Icons.xaml。</summary>
    public static string Icon(string key) => (string)Application.Current.Resources[key];

    /// <summary>启动时把焦点放在导航上，避免搜索框一开始就处于输入状态。</summary>
    public bool FocusNavigation() => HomeItem.Focus(FocusState.Programmatic);

    void IMotionParticipant.SettleMotion() => SettleAll();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SettleAll();
        navigator.Navigated -= OnNavigated;
        ViewModel.Libraries.CollectionChanged -= OnLibrariesChanged;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        SizeChanged -= OnSizeChanged;
        ActualThemeChanged -= OnActualThemeChanged;
        smoothScroll.Dispose();
    }

    // 选中即导航：鼠标、键盘和辅助技术的"选择"都走这里；与当前页相同的路由由 Navigator 忽略。
    private void OnHomeChecked(object sender, RoutedEventArgs e) => navigator.Navigate(Route.Home);
    private void OnRecentChecked(object sender, RoutedEventArgs e) => navigator.Navigate(Route.Recent);
    private void OnSettingsChecked(object sender, RoutedEventArgs e) => navigator.Navigate(Route.Settings);

    private void OnLibraryChecked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string id) navigator.Navigate(Route.Library(id));
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        Search();
    }

    private void OnSearchClick(object sender, RoutedEventArgs e) => Search();

    private void Search()
    {
        var text = SearchBox.Text.Trim();
        if (IsSearchable(text)) navigator.Navigate(Route.Search(text));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        highContrast = accessibility.HighContrast;
        QueueSync(animate: false);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => SettleAll();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (gliding) StopGlide(commitSteady: true);
        HideHover(animate: false);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        highContrast = accessibility.HighContrast;
        if (highContrast) SettleAll();
    }

    private void OnNavigated(object? sender, NavigatedEventArgs e) => QueueSync(animate: true);

    private void OnLibrariesChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueSync(animate: false);

    private void OnLibraryPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not RadioButton button) return;
        button.PointerEntered -= OnNavItemPointerEntered;
        button.PointerEntered += OnNavItemPointerEntered;
        var isCurrent = IsCurrentActiveButton(button);
        if (isCurrent) activeItem = button;
        SetSteadyVisual(button, shown: isCurrent && !gliding, animate: false);
    }

    private void OnLibraryClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not RadioButton button) return;
        button.PointerEntered -= OnNavItemPointerEntered;
        if (ReferenceEquals(hoveredItem, button))
        {
            hoveredItem = null;
            HideHover(animate: false);
        }
        if (ReferenceEquals(activeItem, button)) activeItem = null;
        SetSteadyVisual(button, shown: false, animate: false);
    }

    private void OnNavScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (gliding) StopGlide(commitSteady: true);
        if (hoverVisible)
        {
            hoveredItem = null;
            HideHover(animate: true);
        }
    }

    private void OnNavItemPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (disposed || sender is not RadioButton item || !item.IsEnabled) return;
        if (ScrollHoverGuard.IsSuppressed) return;
        hoveredItem = item;
        if (highContrast || ReferenceEquals(item, activeItem) || item.IsChecked == true)
        {
            HideHover(animate: true);
            return;
        }
        ShowHoverFor(item);
    }

    private void OnNavAreaPointerExited(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(NavContent).Position;
        if (point.X >= 0 && point.Y >= 0 && point.X < NavContent.ActualWidth && point.Y < NavContent.ActualHeight) return;
        hoveredItem = null;
        HideHover(animate: true);
    }

    private void ShowHoverFor(RadioButton item)
    {
        if (!TryGetRect(item, NavContent, out var rect) || rect.Width <= 0 || rect.Height <= 0) return;
        if (double.IsNaN(NavHoverHighlight.Width) || Math.Abs(NavHoverHighlight.Width - rect.Width) > 0.5) NavHoverHighlight.Width = rect.Width;
        if (double.IsNaN(NavHoverHighlight.Height) || Math.Abs(NavHoverHighlight.Height - rect.Height) > 0.5) NavHoverHighlight.Height = rect.Height;

        var target = new Vector3((float)rect.X, (float)rect.Y, 0);
        var canAnimate = IsLoaded && Motion.AnimationsEnabled && Motion.IsActive(this) && !Motion.IsEntranceSuppressed(this);
        if (!hoverVisible || !canAnimate)
        {
            hoverVisual.Properties.StopAnimation("Translation");
            hoverVisual.Properties.InsertVector3("Translation", target);
        }
        else
        {
            var compositor = hoverVisual.Compositor;
            using var ease = Motion.CreateEasing(compositor, Motion.EaseOut);
            using var move = compositor.CreateVector3KeyFrameAnimation();
            move.Duration = TimeSpan.FromMilliseconds(125);
            move.InsertKeyFrame(1f, target, ease);
            hoverVisual.Properties.StartAnimation("Translation", move);
        }

        hoverVisible = true;
        if (canAnimate) Motion.AnimateOpacity(NavHoverHighlight, 1f, TimeSpan.FromMilliseconds(105));
        else Motion.SetOpacity(NavHoverHighlight, 1f);
    }

    private void HideHover(bool animate, int durationMs = 110)
    {
        if (!hoverVisible && hoverVisual.Opacity <= 0.001f) return;
        hoverVisible = false;
        if (animate && IsLoaded && Motion.AnimationsEnabled && Motion.IsActive(this) && !Motion.IsEntranceSuppressed(this))
            Motion.AnimateOpacity(NavHoverHighlight, 0f, TimeSpan.FromMilliseconds(durationMs));
        else
            Motion.SetOpacity(NavHoverHighlight, 0f);
    }

    private void QueueSync(bool animate)
    {
        if (disposed) return;
        syncQueuedAnimate |= animate;
        if (syncQueued) return;
        syncQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (disposed) return;
            var shouldAnimate = syncQueuedAnimate;
            syncQueued = false;
            syncQueuedAnimate = false;
            SyncActive(shouldAnimate);
        });
    }

    private void SyncActive(bool animate)
    {
        if (disposed) return;
        var next = FindActiveRadioButton();
        var previous = activeItem;
        if (ReferenceEquals(next, previous))
        {
            if (!gliding && next is not null) SetSteadyVisual(next, shown: true, animate: false);
            return;
        }

        var continuingGlide = gliding;
        var hasFromRect = false;
        Rect fromRect = default;
        if (!continuingGlide && previous is { IsLoaded: true })
            hasFromRect = TryGetRect(previous, MotionLayer, out fromRect) && fromRect.Width > 0 && fromRect.Height > 0;

        activeItem = next;

        if (next is null)
        {
            StopGlide(commitSteady: false);
            if (previous is not null)
                SetSteadyVisual(previous, shown: false, animate: animate && CanAnimateMotion());
            return;
        }

        if (ReferenceEquals(hoveredItem, next)) HideHover(animate: true, durationMs: 180);

        var canAnimate = animate && CanAnimateMotion();
        Rect toRect = default;
        var hasToRect = next.IsLoaded && TryGetRect(next, MotionLayer, out toRect) && toRect.Width > 0 && toRect.Height > 0;

        if (canAnimate && hasToRect && (continuingGlide || (hasFromRect && IsVisibleWithinSidebar(fromRect))) && IsVisibleWithinSidebar(toRect))
        {
            if (previous is not null) SetSteadyVisual(previous, shown: false, animate: false);
            SetSteadyVisual(next, shown: false, animate: false);
            StartActiveGlide(fromRect, toRect, continuingGlide);
            return;
        }

        StopGlide(commitSteady: false);
        if (previous is not null) SetSteadyVisual(previous, shown: false, animate: false);
        SetSteadyVisual(next, shown: true, animate: canAnimate && previous is null);
    }

    private void StartActiveGlide(Rect fromRect, Rect toRect, bool continuing)
    {
        ReleaseGlideBatch();
        gliding = true;

        if (double.IsNaN(GlideFill.Width) || Math.Abs(GlideFill.Width - toRect.Width) > 0.5) GlideFill.Width = toRect.Width;
        if (double.IsNaN(GlideFill.Height) || Math.Abs(GlideFill.Height - toRect.Height) > 0.5) GlideFill.Height = toRect.Height;

        var targetFill = new Vector3((float)toRect.X, (float)toRect.Y, 0);
        var toPillY = toRect.Y + (toRect.Height - PillHeight) / 2.0;
        var pillX = (float)(toRect.X + PillInsetX);
        var targetPill = new Vector3(pillX, (float)toPillY, 0);

        double startPillY;
        if (continuing)
        {
            startPillY = glidePillVisual.Properties.TryGetVector3("Translation", out var current) == CompositionGetValueStatus.Succeeded
                ? current.Y
                : toPillY;
        }
        else
        {
            startPillY = fromRect.Y + (fromRect.Height - PillHeight) / 2.0;
            glideFillVisual.Properties.StopAnimation("Translation");
            glideFillVisual.Properties.InsertVector3("Translation", new Vector3((float)fromRect.X, (float)fromRect.Y, 0));
            glideFillVisual.Opacity = 1f;

            glidePillVisual.Properties.StopAnimation("Translation");
            glidePillVisual.StopAnimation("Scale");
            glidePillVisual.Properties.InsertVector3("Translation", new Vector3((float)(fromRect.X + PillInsetX), (float)startPillY, 0));
            glidePillVisual.Scale = Vector3.One;
            glidePillVisual.Opacity = 1f;
        }

        var delta = toPillY - startPillY;
        var dist = Math.Abs(delta);
        var dir = Math.Sign(delta);
        var fillDuration = TimeSpan.FromMilliseconds(Math.Clamp(190 + dist * 0.20, 190, 260));
        var pillDuration = TimeSpan.FromMilliseconds(Math.Clamp(240 + dist * 0.24, 240, 320));

        var compositor = glidePillVisual.Compositor;
        glideBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        glideBatch.Completed += OnGlideCompleted;

        using var launchEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
        using var pullEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.25f, 0.92f), new Vector2(0.32f, 1f));
        using var settleEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.30f, 0f), new Vector2(0.20f, 1f));

        using var fillMove = compositor.CreateVector3KeyFrameAnimation();
        fillMove.Duration = fillDuration;
        fillMove.InsertKeyFrame(1f, targetFill, launchEase);
        glideFillVisual.Properties.StartAnimation("Translation", fillMove);

        if (continuing || dist < 4)
        {
            using var pillDirect = compositor.CreateVector3KeyFrameAnimation();
            pillDirect.Duration = fillDuration;
            pillDirect.InsertKeyFrame(1f, targetPill, launchEase);
            glidePillVisual.Properties.StartAnimation("Translation", pillDirect);

            using var pillResetScale = compositor.CreateVector3KeyFrameAnimation();
            pillResetScale.Duration = fillDuration;
            pillResetScale.InsertKeyFrame(1f, Vector3.One, launchEase);
            glidePillVisual.StartAnimation("Scale", pillResetScale);
        }
        else
        {
            // 纵向液滴微弹滑移：前端先探向目标把竖条拉长，尾端随后轻快收拢并微幅缓冲落位。
            var extraStretch = Math.Min(dist * 0.42, 18.0);
            var stretchedHeight = PillHeight + extraStretch;
            var stretchY = (float)(stretchedHeight / PillHeight);
            var stretchX = (float)Math.Clamp(1.0 - extraStretch * 0.008, 0.85, 0.94);
            var leadProgress = dist > 48 ? 0.82 : 0.88;
            double midTop, midBottom;
            if (dir >= 0)
            {
                midBottom = startPillY + PillHeight + dist * leadProgress;
                midTop = midBottom - stretchedHeight;
            }
            else
            {
                midTop = startPillY - dist * leadProgress;
                midBottom = midTop + stretchedHeight;
            }
            var midY = (float)((midTop + midBottom - PillHeight) / 2.0);
            var overshoot = (float)(dir * (dist > 48 ? 1.5 : 1.0));

            using var pillMove = compositor.CreateVector3KeyFrameAnimation();
            pillMove.Duration = pillDuration;
            pillMove.InsertKeyFrame(0.34f, new Vector3(pillX, midY, 0), launchEase);
            pillMove.InsertKeyFrame(0.72f, new Vector3(pillX, (float)toPillY + overshoot, 0), pullEase);
            pillMove.InsertKeyFrame(1f, targetPill, settleEase);
            glidePillVisual.Properties.StartAnimation("Translation", pillMove);

            using var pillScale = compositor.CreateVector3KeyFrameAnimation();
            pillScale.Duration = pillDuration;
            pillScale.InsertKeyFrame(0.34f, new Vector3(stretchX, stretchY, 1f), launchEase);
            pillScale.InsertKeyFrame(0.72f, new Vector3(1.05f, 0.90f, 1f), pullEase);
            pillScale.InsertKeyFrame(1f, Vector3.One, settleEase);
            glidePillVisual.StartAnimation("Scale", pillScale);
        }

        glideBatch.End();
    }

    private void OnGlideCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (!ReferenceEquals(sender, glideBatch)) return;
        StopGlide(commitSteady: true);
    }

    private void ReleaseGlideBatch()
    {
        if (glideBatch is null) return;
        glideBatch.Completed -= OnGlideCompleted;
        glideBatch.Dispose();
        glideBatch = null;
    }

    private void StopGlide(bool commitSteady)
    {
        ReleaseGlideBatch();
        gliding = false;
        glideFillVisual.Properties.StopAnimation("Translation");
        glideFillVisual.Opacity = 0;
        glidePillVisual.Properties.StopAnimation("Translation");
        glidePillVisual.StopAnimation("Scale");
        glidePillVisual.Scale = Vector3.One;
        glidePillVisual.Opacity = 0;
        if (commitSteady && activeItem is not null)
            SetSteadyVisual(activeItem, shown: true, animate: false);
    }

    private void SettleAll()
    {
        StopGlide(commitSteady: true);
        hoveredItem = null;
        HideHover(animate: false);
        smoothScroll.Stop();
    }

    private bool CanAnimateMotion() =>
        IsLoaded && !highContrast && Motion.AnimationsEnabled && Motion.IsActive(this) && !Motion.IsEntranceSuppressed(this);

    private bool IsVisibleWithinSidebar(Rect rect) =>
        rect.Bottom > -4 && rect.Top < MotionLayer.ActualHeight + 4;

    private bool IsCurrentActiveButton(RadioButton button)
    {
        if (ReferenceEquals(button, HomeItem)) return ViewModel.IsHomeActive;
        if (ReferenceEquals(button, RecentItem)) return ViewModel.IsRecentActive;
        if (ReferenceEquals(button, SettingsItem)) return ViewModel.IsSettingsActive;
        if (button.Tag is string id)
        {
            foreach (var lib in ViewModel.Libraries)
                if (lib.Id == id) return lib.IsActive;
        }
        return false;
    }

    private RadioButton? FindActiveRadioButton()
    {
        if (ViewModel.IsHomeActive) return HomeItem;
        if (ViewModel.IsRecentActive) return RecentItem;
        if (ViewModel.IsSettingsActive) return SettingsItem;
        for (var i = 0; i < ViewModel.Libraries.Count; i++)
        {
            if (!ViewModel.Libraries[i].IsActive) continue;
            if (LibrariesRepeater.TryGetElement(i) is { } element) return element.As<RadioButton>();
            return null;
        }
        return null;
    }

    private static void SetSteadyVisual(RadioButton item, bool shown, bool animate)
    {
        var (fill, pill) = FindParts(item);
        var opacity = shown ? 1f : 0f;
        var pillScale = new Vector3(1f, shown ? 1f : CollapsedPillScale, 1f);
        if (fill is not null)
        {
            if (animate) Motion.AnimateOpacity(fill, opacity, shown ? Motion.Feedback : Motion.Exit);
            else Motion.SetOpacity(fill, opacity);
        }
        if (pill is not null)
        {
            if (animate)
            {
                Motion.AnimateOpacity(pill, opacity, shown ? Motion.Feedback : Motion.Exit);
                Motion.AnimateScale(pill, pillScale, shown ? Motion.Content : Motion.Exit);
            }
            else
            {
                Motion.SetOpacity(pill, opacity);
                Motion.SetScale(pill, pillScale);
            }
        }
    }

    private static (Border? Fill, Border? Pill) FindParts(DependencyObject parent)
    {
        Border? fill = null;
        Border? pill = null;
        VisitParts(parent, 4, ref fill, ref pill);
        return (fill, pill);
    }

    private static void VisitParts(DependencyObject parent, int depth, ref Border? fill, ref Border? pill)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Border border)
            {
                if (border.Name == "ActiveFill") fill = border;
                else if (border.Name == "Pill") pill = border;
                if (fill is not null && pill is not null) return;
            }
            if (depth > 1) VisitParts(child, depth - 1, ref fill, ref pill);
        }
    }

    private static bool TryGetRect(UIElement element, UIElement relativeTo, out Rect rect)
    {
        rect = default;
        if (element is not FrameworkElement fe || fe.ActualWidth <= 0 || fe.ActualHeight <= 0) return false;
        try
        {
            var origin = element.TransformToVisual(relativeTo).TransformPoint(new Point(0, 0));
            rect = new Rect(origin, new Size(fe.ActualWidth, fe.ActualHeight));
            return double.IsFinite(rect.X) && double.IsFinite(rect.Y);
        }
        catch
        {
            return false;
        }
    }
}
