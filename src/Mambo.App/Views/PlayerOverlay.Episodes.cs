using System.Diagnostics;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Mambo.Core.Contracts;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinRT;

namespace Mambo.App.Views;

public sealed partial class PlayerOverlay
{
    private const double ViewportInset = 12;
    private const int EpisodeGridColumns = 4;
    private const double EpisodeGridRowStride = 44;
    private const double EpisodeListRowStride = 40;
    private const double EpisodeItemHeight = 38;
    private bool useEpisodeGrid;
    private bool episodeTargetVisible;
    private bool episodeSliding;
    private long episodeSlideStarted;
    private double episodeSlideFrom;
    private string? lastScrolledEpisodeId;
    private bool pendingEpisodeScroll;
    private bool pendingEpisodeScrollAnimate;
    private int episodeScrollVersion;

    internal void ToggleEpisodes() => ToggleEpisodePanel(animate: true);

    private void ToggleEpisodePanel(bool animate)
    {
        if (disposed || presentationFrozen || closing || transitionActive || window.IsImmersive || !ViewModel.ShowEpisodePanelSlot) return;
        episodePanelCollapsed = !episodePanelCollapsed;
        UpdateEpisodePanel(animate && CanAnimate);
        layoutSave = SaveEpisodePreferenceAsync(null, episodePanelCollapsed, layoutSave);
    }

    private void UpdateEpisodePanel(bool animate = false)
    {
        if (disposed || presentationFrozen) return;
        UpdateEpisodeContentVisibility();
        var available = ViewModel.ShowEpisodePanelSlot && !window.IsImmersive;
        var visible = available && !episodePanelCollapsed;
        if (available == episodesAvailable && visible == episodeTargetVisible) return;
        episodesAvailable = available;
        UpdateEpisodeViewportWidths();
        if (visible != episodeTargetVisible)
        {
            episodeTargetVisible = visible;
            if (!visible && XamlRoot is not null && IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, EpisodePanel))
                Focus(FocusState.Programmatic);
            EpisodePanel.IsHitTestVisible = visible;
            if (visible && !EpisodePanelVisible)
            {
                EpisodePanel.Visibility = Visibility.Visible;
                // 只补上隐藏期间的换集；重复开关不打断用户滚动位置。
                QueueScrollCurrentEpisodeIntoView(force: false, animate: false);
                if (animate)
                {
                    EpisodePanel.UpdateLayout();
                    AlignEpisodeBeforeReveal();
                }
            }
            episodeSlideFrom = EpisodePanel.Opacity;
            if (animate && episodeSlideFrom != EpisodeSlideTarget)
            {
                episodeSlideStarted = Stopwatch.GetTimestamp();
                if (!episodeSliding)
                {
                    episodeSliding = true;
                    CompositionTarget.Rendering += OnEpisodeSlideFrame;
                }
            }
            else FinishEpisodeSlide();
        }
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private double EpisodeSlideTarget => episodeTargetVisible ? 1 : 0;

    private void OnEpisodeSlideFrame(object? sender, object args)
    {
        var duration = Motion.Content.TotalSeconds * Math.Abs(EpisodeSlideTarget - episodeSlideFrom);
        var elapsed = Stopwatch.GetElapsedTime(episodeSlideStarted).TotalSeconds;
        if (elapsed >= duration || !CanAnimate)
        {
            FinishEpisodeSlide();
            return;
        }
        var progress = MotionCurves.SampleCubicBezier(Motion.ModeEase, elapsed / duration);
        ApplyEpisodeSlide(episodeSlideFrom + (EpisodeSlideTarget - episodeSlideFrom) * progress);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyEpisodeSlide(double progress)
    {
        // 只改变占位宽度。面板内容保持定宽，随画面右缘整体移出窗口。
        EpisodePanel.Opacity = progress;
        EpisodeColumn.Width = new GridLength(window.IsImmersive ? 0 :
            ViewportInset + (EpisodePanel.Width - ViewportInset) * progress);
    }

    private void FinishEpisodeSlide()
    {
        ApplyEpisodeSlide(EpisodeSlideTarget);
        EpisodePanel.Visibility = episodeTargetVisible ? Visibility.Visible : Visibility.Collapsed;
        if (!episodeSliding) return;
        CompositionTarget.Rendering -= OnEpisodeSlideFrame;
        episodeSliding = false;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SettleEpisodeMotion()
    {
        if (episodeSliding) FinishEpisodeSlide();
        episodeGridTransition.Settle();
        episodeListTransition.Settle();
    }

    private void UpdateEpisodeContentVisibility()
    {
        var pending = ViewModel.IsEpisodesPending;
        EpisodeGridSkeleton.Visibility = EpisodeListSkeleton.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        EpisodeGridScroll.Visibility = EpisodeListScroll.Visibility = pending ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AlignEpisodeBeforeReveal()
    {
        if (!disposed && !presentationFrozen && pendingEpisodeScroll && EpisodePanelVisible)
            TryScrollCurrentEpisodeIntoView(animate: false);
    }

    private void OnEpisodeScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!disposed && !presentationFrozen && pendingEpisodeScroll && EpisodePanelVisible)
            TryScrollCurrentEpisodeIntoView(pendingEpisodeScrollAnimate);
    }

    private void SyncCurrentEpisodeScroll()
    {
        if (disposed || presentationFrozen || !ViewModel.HasEpisodes) return;
        var currentId = ViewModel.ActiveEpisodeId;
        if (string.IsNullOrEmpty(currentId) || currentId == lastScrolledEpisodeId) return;
        var animate = lastScrolledEpisodeId is not null;
        QueueScrollCurrentEpisodeIntoView(force: false, animate);
    }

    private void QueueScrollCurrentEpisodeIntoView(bool force, bool animate)
    {
        if (disposed || presentationFrozen || !ViewModel.HasEpisodes) return;
        var currentId = ViewModel.ActiveEpisodeId;
        if (string.IsNullOrEmpty(currentId)) return;
        if (!force && currentId == lastScrolledEpisodeId) return;
        pendingEpisodeScroll = true;
        pendingEpisodeScrollAnimate = animate;
        if (!EpisodePanelVisible) return;
        var version = ++episodeScrollVersion;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (disposed || presentationFrozen || version != episodeScrollVersion) return;
            TryScrollCurrentEpisodeIntoView(animate);
        });
    }

    private void TryScrollCurrentEpisodeIntoView(bool animate)
    {
        if (disposed || presentationFrozen || !EpisodePanelVisible || !ViewModel.HasEpisodes)
        {
            pendingEpisodeScroll = false;
            return;
        }
        var currentId = ViewModel.ActiveEpisodeId;
        if (string.IsNullOrEmpty(currentId))
        {
            pendingEpisodeScroll = false;
            return;
        }
        var index = -1;
        for (var i = 0; i < ViewModel.Episodes.Count; i++)
        {
            if (ViewModel.Episodes[i].ItemId == currentId) { index = i; break; }
        }
        if (index < 0)
        {
            pendingEpisodeScroll = false;
            return;
        }
        // 交叉淡变时两套模板都可见，只定位目标布局。
        var grid = useEpisodeGrid;
        var scroller = grid ? EpisodeGridScroll : EpisodeListScroll;
        var repeater = grid ? EpisodeGrid : EpisodeList;
        if (scroller.ViewportHeight <= 0)
        {
            pendingEpisodeScroll = true;
            pendingEpisodeScrollAnimate = animate;
            return;
        }
        var expectedHeight = grid
            ? repeater.Margin.Top + repeater.Margin.Bottom + Math.Ceiling((double)ViewModel.Episodes.Count / EpisodeGridColumns) * EpisodeGridRowStride
            : repeater.Margin.Top + repeater.Margin.Bottom + ViewModel.Episodes.Count * EpisodeListRowStride;
        if (scroller.ScrollableHeight <= 0 && expectedHeight > scroller.ViewportHeight + 2)
        {
            pendingEpisodeScroll = true;
            pendingEpisodeScrollAnimate = animate;
            return;
        }
        pendingEpisodeScroll = false;
        lastScrolledEpisodeId = currentId;
        if (scroller.ScrollableHeight <= 0) return;

        double itemTop;
        double itemHeight;
        if (repeater.TryGetElement(index) is FrameworkElement { ActualHeight: > 0 } realized &&
            ReferenceEquals(VisualTreeHelper.GetParent(realized), repeater))
        {
            itemTop = realized.TransformToVisual(repeater).TransformPoint(new(0, 0)).Y + repeater.Margin.Top;
            itemHeight = realized.ActualHeight;
        }
        else if (grid)
        {
            itemTop = repeater.Margin.Top + (index / EpisodeGridColumns) * EpisodeGridRowStride;
            itemHeight = EpisodeItemHeight;
        }
        else
        {
            itemTop = repeater.Margin.Top + index * EpisodeListRowStride;
            itemHeight = EpisodeItemHeight;
        }
        var target = MotionCurves.ComputeEpisodeScrollOffset(
            itemTop, itemHeight, scroller.VerticalOffset, scroller.ViewportHeight, scroller.ScrollableHeight);
        if (target is { } offset)
            scroller.ChangeView(null, offset, null, disableAnimation: !animate || !CanAnimate);
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateEpisodeViewportWidths();
        UpdateViewportClip();
    }

    private void OnEpisodeLayoutChecked(object sender, RoutedEventArgs e) => SetEpisodeLayout(ReferenceEquals(sender, EpisodeGridButton));

    private void SetEpisodeLayout(bool grid)
    {
        if (disposed || presentationFrozen || closing || transitionActive || grid == useEpisodeGrid) return;
        useEpisodeGrid = grid;
        QueueScrollCurrentEpisodeIntoView(force: true, animate: false);
        PresentEpisodeLayout(episodeTargetVisible && CanAnimate);
        // 写入按点击次序串行；原子变换保留同时修改的其他设置。关闭播放页不取消已确认的偏好。
        layoutSave = SaveEpisodePreferenceAsync(grid, null, layoutSave);
    }

    private void PresentEpisodeLayout(bool animate)
    {
        (useEpisodeGrid ? EpisodeGridButton : EpisodeListButton).IsChecked = true;
        EpisodeGridLayout.IsHitTestVisible = useEpisodeGrid;
        EpisodeListLayout.IsHitTestVisible = !useEpisodeGrid;
        _ = (useEpisodeGrid ? episodeListTransition : episodeGridTransition).CloseAsync(animate);
        _ = (useEpisodeGrid ? episodeGridTransition : episodeListTransition).OpenAsync(animate);
    }

    private async Task SaveEpisodePreferenceAsync(bool? grid, bool? collapsed, Task previousSave)
    {
        await previousSave;
        try
        {
            await settings.UpdateAsync(current => current with
            {
                UseEpisodeGrid = grid ?? current.UseEpisodeGrid,
                EpisodePanelCollapsed = collapsed ?? current.EpisodePanelCollapsed
            });
        }
        catch (Exception exception) when (exception is AppException or IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // ToastService 是窗口级服务；外部会话关闭后也不能静默隐藏保存失败。
            toasts.Show(ToastKind.Warning, "选集偏好暂时未能保存，下次打开会使用原设置。");
        }
        catch (OperationCanceledException)
        {
            toasts.Show(ToastKind.Warning, "选集偏好保存已取消，下次打开会使用原设置。");
        }
    }

    private void OnEpisodeClick(object sender, RoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl || sender is not Button { Tag: string id }) return;
        SelectEpisode(id);
    }

    private void SelectEpisode(string itemId)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl || !ViewModel.Episodes.Any(episode => episode.ItemId == itemId)) return;
        Run(() => session.SelectEntryAsync(itemId, lifetime.Token));
    }

    private void OnEpisodeElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        // 退场树首次布局仍可能实现模板；冻结后只隔离新节点，最终 Dispose 才移除此钩子。
        if (disposed || presentationFrozen)
        {
            if (args.Element is Button retired) retired.Click -= OnEpisodeClick;
            DisableFrozenInput(args.Element);
            return;
        }
        // Both episode templates have a Button as their root.
        var button = args.Element.As<Button>();
        if (!episodeButtons.Any(reference => reference.TryGetTarget(out var existing) && ReferenceEquals(existing, button)))
            episodeButtons.Add(new(button));
    }

    private void DetachEpisodeTemplateEvents(DependencyObject node)
    {
        if (node is Button button) button.Click -= OnEpisodeClick;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            DetachEpisodeTemplateEvents(VisualTreeHelper.GetChild(node, index));
    }

    internal async Task FlushPreferencesAsync()
    {
        // 关闭期间禁止再发起布局修改；外部调用也能等到其观察时刻的最新一笔写入。
        Task pending;
        do
        {
            pending = layoutSave;
            await pending;
        } while (!ReferenceEquals(pending, layoutSave));
    }
}
