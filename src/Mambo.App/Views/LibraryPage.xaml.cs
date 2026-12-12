using System.ComponentModel;
using System.Numerics;
using System.Runtime.ExceptionServices;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Mambo.App.Views.Controls;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace Mambo.App.Views;

public sealed partial class LibraryPage : UserControl, INavigablePage, ITransitionReadyPage, IMotionParticipant, IDisposable
{
    private readonly GridLoader loader;
    private readonly ReflowAnimator reflow;
    private readonly WindowContext window;
    private readonly Dictionary<UIElement, CompositionScopedBatch> animations = [];
    private readonly PageInputScope resultsInput;
    private readonly PageInputScope filterInput;
    private readonly PageInputScope sortInput;
    private readonly Visual filterVisual;
    private readonly Visual scrollerVisual;
    private readonly CompositionPropertySet filterMotion;
    private readonly InsetClip filterClip;
    private readonly InsetClip resultsClip;
    private readonly PointerEventHandler sortRootPointerHandler;
    private readonly KeyEventHandler sortKeyHandler;
    private readonly MenuTransition sortTransition;
    private CompositionScopedBatch? filterBatch;
    private TaskCompletionSource? filterCompletion;
    private UIElement? sortEventRoot;
    private long filterGeneration;
    private long filterBatchGeneration;
    private float expandedOccupancy;
    private float committedOccupancy;
    private double filterScrollOffset;
    private bool filterTargetOpen;
    private bool settlingFilter;
    private bool sortOpen;
    private WindowMotionObserver? motionObserver;
    private PagedCards observedCards;
    private ResultBranch displayedBranch;
    private bool branchQueued;
    private bool active;
    private bool disposed;

    public LibraryPage(LibraryViewModel viewModel, WindowContext window)
    {
        ArgumentNullException.ThrowIfNull(window);
        this.window = window;
        ViewModel = viewModel;
        InitializeComponent();
        resultsInput = new PageInputScope(Scroller, ExceptionDispatchInfo.Throw);
        filterInput = new PageInputScope(FilterPanel, ExceptionDispatchInfo.Throw);
        sortInput = new PageInputScope(SortMenu, ExceptionDispatchInfo.Throw);
        filterInput.SetEnabled(false);
        sortInput.SetEnabled(false);
        sortTransition = new MenuTransition(SortMenu);
        ElementCompositionPreview.SetIsTranslationEnabled(Scroller, true);
        filterVisual = ElementCompositionPreview.GetElementVisual(FilterPanel);
        scrollerVisual = ElementCompositionPreview.GetElementVisual(Scroller);
        scrollerVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        filterVisual.Opacity = 0;
        filterMotion = filterVisual.Compositor.CreatePropertySet();
        filterMotion.InsertScalar("Occupancy", 0);
        filterClip = filterVisual.Compositor.CreateInsetClip();
        resultsClip = filterVisual.Compositor.CreateInsetClip();
        sortRootPointerHandler = OnSortRootPointerPressed;
        sortKeyHandler = OnSortKeyDown;
        window.ActiveChanged += OnWindowActiveChanged;
        loader = new GridLoader(Scroller, () => ViewModel.Cards);
        observedCards = ViewModel.Cards;
        reflow = new ReflowAnimator(Grid);
        observedCards.BeforeItemsShift += OnBeforeItemsShift;
        observedCards.PropertyChanged += OnCardsChanged;
        displayedBranch = GetBranch();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.ResultsReplaced += OnResultsReplaced;
        ApplyFilterState();
        ApplySortState();
    }

    public LibraryViewModel ViewModel { get; }
#if MAMBO_DIAGNOSTICS
    internal SmoothWheelScroller Wheel => loader.Wheel;
#endif

    internal Task PendingFilterTransition => filterCompletion?.Task ?? Task.CompletedTask;
    internal Task PendingSortTransition => sortTransition.PendingTransition;
    internal bool IsFilterTransitioning => filterCompletion is not null;
    internal bool IsSortOpen => sortOpen;
    internal bool IsSortPresented => SortMenu.Visibility == Visibility.Visible;
    internal bool GlobalSortHandlersAttached => sortEventRoot is not null;

    private bool CanAnimate => active && IsLoaded && window.IsActive && Motion.IsActive(this) &&
        !Motion.IsEntranceSuppressed(this) && (motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled);

    Task ITransitionReadyPage.WaitForPresentationAsync(CancellationToken cancellationToken) =>
        loader.WaitForPresentationAsync(cancellationToken);

    public void OnNavigatedTo(NavEntry entry, NavigationMode mode, bool created)
    {
        ArgumentNullException.ThrowIfNull(entry);
        active = true;
        ViewModel.SetFilterOptionsActive(IsLoaded && ViewModel.FiltersOpen);
        SettleFilter(remeasure: true);
        displayedBranch = GetBranch();
        loader.SetActive(true);
        if (created) _ = loader.RestoreAsync(entry.VerticalOffset);
        else DispatcherQueue.TryEnqueue(loader.Check);
    }

    public void OnNavigatedFrom(NavEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        active = false;
        ViewModel.SetFilterOptionsActive(false);
        SettleMotion();
        RequestSortOpen(false, animate: false, restoreFocus: false);
        loader.SetActive(false);
        entry.VerticalOffset = Scroller.VerticalOffset;
    }

    public void Refresh() => _ = ViewModel.RefreshAsync();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        active = false;
        RequestSortOpen(false, animate: false, restoreFocus: false);
        SettleMotion();
        resultsInput.Dispose();
        filterInput.Dispose();
        sortInput.Dispose();
        sortTransition.Dispose();
        filterClip.Dispose();
        resultsClip.Dispose();
        filterMotion.Dispose();
        ClearSortOptions();
        window.ActiveChanged -= OnWindowActiveChanged;
        motionObserver?.Dispose();
        motionObserver = null;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        BodyHost.SizeChanged -= OnBodySizeChanged;
        FilterPanel.SizeChanged -= OnFilterSizeChanged;
        FilterButton.Click -= OnFilterClick;
        SortButton.Click -= OnSortButtonClick;
        observedCards.PropertyChanged -= OnCardsChanged;
        observedCards.BeforeItemsShift -= OnBeforeItemsShift;
        reflow.Dispose();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.ResultsReplaced -= OnResultsReplaced;
        loader.Dispose();
        ViewModel.Dispose();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (disposed) return;
        motionObserver ??= new WindowMotionObserver(window, DispatcherQueue, OnMotionChanged);
        loader.SetActive(active);
        ViewModel.SetFilterOptionsActive(active && ViewModel.FiltersOpen);
        SettleFilter(remeasure: true);
        if (!motionObserver.AnimationsEnabled) SettleMotion();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (disposed) return;
        ViewModel.SetFilterOptionsActive(false);
        loader.SetActive(false);
        RequestSortOpen(false, animate: false, restoreFocus: false);
        SettleMotion();
        motionObserver?.Dispose();
        motionObserver = null;
    }

    private void OnMotionChanged(bool enabled)
    {
        if (!disposed && !enabled) SettleMotion();
    }

    private void OnWindowActiveChanged(object? sender, EventArgs e)
    {
        if (!disposed && !window.IsActive) SettleMotion();
    }

    void IMotionParticipant.SettleMotion()
    {
        if (!disposed) SettleMotion();
    }

    private void SettleMotion()
    {
        reflow.Cancel();
        while (animations.Count > 0) SettleElement(animations.Keys.First());
        SettleFilter();
        if (!active || !IsLoaded || !Motion.IsActive(this))
            RequestSortOpen(false, animate: false, restoreFocus: false);
        else
            SettleSort();
    }

    private void SettleElement(UIElement element)
    {
        if (animations.Remove(element, out var batch)) batch.Dispose();
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        if (visual.Properties.TryGetVector3("Translation", out _) == CompositionGetValueStatus.Succeeded)
            visual.Properties.StopAnimation("Translation");
        visual.Opacity = 1;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        Motion.SetEntranceSuppressed(element, false);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LibraryViewModel.FiltersOpen) or nameof(LibraryViewModel.HasFilters) or nameof(LibraryViewModel.FilterCount)) ApplyFilterState();
        if (e.PropertyName == nameof(LibraryViewModel.FiltersOpen))
        {
            ViewModel.SetFilterOptionsActive(active && IsLoaded && ViewModel.FiltersOpen);
            ChangeFilterPresentation();
        }
        if (e.PropertyName == nameof(LibraryViewModel.SortLabel)) ApplySortState();
        if (e.PropertyName == nameof(LibraryViewModel.IsApplying)) loader.SetActive(active && !ViewModel.IsApplying);
        if (e.PropertyName == nameof(LibraryViewModel.Cards))
        {
            reflow.Cancel();
            observedCards.BeforeItemsShift -= OnBeforeItemsShift;
            observedCards.PropertyChanged -= OnCardsChanged;
            observedCards = ViewModel.Cards;
            observedCards.BeforeItemsShift += OnBeforeItemsShift;
            observedCards.PropertyChanged += OnCardsChanged;
            loader.NotifySourceChanged();
            QueueBranch();
        }
        if (e.PropertyName is nameof(LibraryViewModel.ShowFilteredEmpty) or nameof(LibraryViewModel.ShowEmpty)) QueueBranch();
    }

    private void OnBeforeItemsShift()
    {
        if (active && window.IsActive) reflow.Capture();
    }

    private void OnCardsChanged(object? sender, PropertyChangedEventArgs e) => QueueBranch();

    private void QueueBranch()
    {
        if (disposed || branchQueued) return;
        branchQueued = true;
        if (!DispatcherQueue.TryEnqueue(ApplyBranch)) branchQueued = false;
    }

    private ResultBranch GetBranch() => ViewModel.Cards.Items.Count > 0 ? ResultBranch.Items
        : ViewModel.Cards.HasError ? ResultBranch.Error
        : ViewModel.Cards.IsLoadingFirst ? ResultBranch.Loading
        : ViewModel.ShowFilteredEmpty ? ResultBranch.FilteredEmpty : ResultBranch.Empty;

    private UIElement BranchElement(ResultBranch branch) => branch switch
    {
        ResultBranch.Items => Grid,
        ResultBranch.Loading => Skeleton,
        ResultBranch.Error => ErrorState,
        ResultBranch.FilteredEmpty => FilteredEmptyState,
        _ => EmptyState,
    };

    private void ApplyBranch()
    {
        branchQueued = false;
        if (disposed) return;
        var next = GetBranch();
        if (next == displayedBranch) return;
        SettleElement(BranchElement(displayedBranch));
        displayedBranch = next;
        FadeIn(BranchElement(next));
    }

    /// <summary>筛选按钮在面板打开或已有筛选条件时保持加深，并同步已选数量提示。</summary>
    private void ApplyFilterState()
    {
        FilterButton.IsChecked = ViewModel.FiltersOpen || ViewModel.HasFilters;
        var label = ViewModel.FilterCount > 0 ? $"筛选，已选 {ViewModel.FilterCount} 项" : "筛选";
        AutomationProperties.SetName(FilterButton, label);
        ToolTipService.SetToolTip(FilterButton, label);
    }

    /// <summary>悬浮菜单列出全部排序选项，当前项左侧打勾并以中等字重强调。</summary>
    private void ApplySortState()
    {
        AutomationProperties.SetName(SortButton, $"排序：{ViewModel.SortLabel}");
        // 入口始终反映当前排序。首次展开前不创建菜单内的按钮、图标和文字。
        if (!sortOpen && SortOptions.Children.Count == 0) return;
        ClearSortOptions();
        var resources = Application.Current.Resources;
        var style = XamlResources.Style(resources, "PopupItemButtonStyle");
        var glyph = (string)resources["IconCheck"];
        var regularFont = XamlResources.FontFamily(resources, "MiSansRegularFontFamily");
        var mediumFont = XamlResources.FontFamily(resources, "MiSansMediumFontFamily");
        foreach (var option in ViewModel.Sorts)
        {
            // 没选中的项也保留勾的位置，文字才能对齐。
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            content.Children.Add(new LineIcon { Glyph = glyph, Width = 14, Height = 14, StrokeWidth = 2, Opacity = option.IsSelected ? 1 : 0 });
            content.Children.Add(new TextBlock
            {
                Text = option.Label,
                FontFamily = option.IsSelected ? mediumFont : regularFont,
                FontWeight = option.IsSelected ? FontWeights.Medium : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                TextLineBounds = TextLineBounds.Full,
            });
            var item = new Button { Style = style, Content = content, Tag = option };
            AutomationProperties.SetName(item, option.IsSelected ? $"{option.Label}，当前排序" : option.Label);
            item.Click += OnSortOptionClick;
            SortOptions.Children.Add(item);
        }
    }

    private void OnResultsReplaced(object? sender, EventArgs e)
    {
        loader.CancelRestore();
        filterScrollOffset = 0;
        Scroller.JumpTo(0);
        QueueBranch();
    }

    private void OnFilterClick(object sender, RoutedEventArgs e)
    {
        ViewModel.FiltersOpen = !ViewModel.FiltersOpen;
        // ToggleButton 点击后会自己翻转选中态，这里按实际状态改回来。
        ApplyFilterState();
    }

    private void ClearSortOptions()
    {
        foreach (var item in SortOptions.Children.OfType<Button>()) item.Click -= OnSortOptionClick;
        SortOptions.Children.Clear();
    }

    private void ChangeFilterPresentation()
    {
        if (disposed) return;
        var open = ViewModel.FiltersOpen;
        if (open == filterTargetOpen) return;
        if (!CanAnimate)
        {
            SettleFilter(remeasure: open);
            return;
        }

        var reversing = IsFilterTransitioning;
        if (!reversing) filterScrollOffset = Scroller.VerticalOffset;
        if (!reversing && open) expandedOccupancy = MeasureFilterOccupancy();
        if (expandedOccupancy <= 0)
        {
            SettleFilter(remeasure: open);
            return;
        }

        if (resultsInput.CaptureFocus() || !open && filterInput.CaptureFocus())
            FilterButton.Focus(FocusState.Programmatic);
        resultsInput.SetEnabled(false);
        filterInput.SetEnabled(open);
        Motion.SetEntranceSuppressed(Scroller, true);
        filterTargetOpen = open;
        FilterPanel.Visibility = Visibility.Visible;

        var superseded = filterCompletion;
        filterGeneration++;
        ReleaseFilterBatch();
        filterCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        superseded?.TrySetResult();
        try
        {
            if (!reversing)
            {
                // Both directions use the full viewport, so revealing the bottom never exposes a gap.
                filterMotion.InsertScalar("Occupancy", committedOccupancy);
                StartFilterGeometry();
                Scroller.Margin = new Thickness(0, 4, 0, 0);
            }

            var compositor = filterVisual.Compositor;
            filterBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            filterBatchGeneration = filterGeneration;
            filterBatch.Completed += OnFilterCompleted;
            using var occupancyEase = Motion.CreateEasing(compositor, Motion.EaseOut);
            using var occupancy = compositor.CreateScalarKeyFrameAnimation();
            occupancy.Duration = Motion.Content;
            occupancy.InsertKeyFrame(1, open ? expandedOccupancy : 0, occupancyEase);
            using var opacityEase = Motion.CreateEasing(compositor, open ? Motion.EaseOut : Motion.EaseIn);
            using var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = open ? Motion.Feedback : Motion.Exit;
            opacity.InsertKeyFrame(1, open ? 1 : 0, opacityEase);
            // Target-only animations retain the compositor's current value when direction changes.
            filterMotion.StartAnimation("Occupancy", occupancy);
            filterVisual.StartAnimation("Opacity", opacity);
            filterBatch.End();
        }
        catch
        {
            SettleFilter();
            throw;
        }
    }

    private float MeasureFilterOccupancy()
    {
        // 首次展开才创建三组 ItemsControl，先绑定已有选项，再测量动画终点。
        _ = FindName("FilterContents");
        FilterPanel.Visibility = Visibility.Visible;
        if (BodyHost.ActualWidth <= 0) return expandedOccupancy;
        FilterPanel.Measure(new Size(BodyHost.ActualWidth, double.PositiveInfinity));
        var margin = FilterPanel.Margin.Top + FilterPanel.Margin.Bottom;
        var maximum = 180 + FilterPanel.BorderThickness.Top + FilterPanel.BorderThickness.Bottom + margin;
        return (float)Math.Clamp(FilterPanel.DesiredSize.Height, 0, maximum);
    }

    private void StartFilterGeometry()
    {
        var compositor = filterVisual.Compositor;
        using var translation = compositor.CreateExpressionAnimation("Vector3(0, state.Occupancy, 0)");
        translation.SetReferenceParameter("state", filterMotion);
        scrollerVisual.Properties.StartAnimation("Translation", translation);
        using var bottom = compositor.CreateExpressionAnimation("state.Occupancy");
        bottom.SetReferenceParameter("state", filterMotion);
        resultsClip.StartAnimation("BottomInset", bottom);
        scrollerVisual.Clip = resultsClip;
        using var reveal = compositor.CreateExpressionAnimation("Max(0, extent * (1 - state.Occupancy / expanded))");
        reveal.SetReferenceParameter("state", filterMotion);
        reveal.SetScalarParameter("expanded", expandedOccupancy);
        reveal.SetScalarParameter("extent", Math.Max(0, expandedOccupancy - (float)(FilterPanel.Margin.Top + FilterPanel.Margin.Bottom)));
        filterClip.StartAnimation("BottomInset", reveal);
        filterVisual.Clip = filterClip;
    }

    private void OnFilterCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (!ReferenceEquals(sender, filterBatch) || filterBatchGeneration != filterGeneration) return;
        SettleFilter();
    }

    private void ReleaseFilterBatch()
    {
        if (filterBatch is null) return;
        filterBatch.Completed -= OnFilterCompleted;
        filterBatch.Dispose();
        filterBatch = null;
    }

    private void SettleFilter(bool remeasure = false)
    {
        if (settlingFilter || filterMotion is null) return;
        settlingFilter = true;
        try
        {
            filterGeneration++;
            ReleaseFilterBatch();
            filterTargetOpen = ViewModel.FiltersOpen;
            if (filterTargetOpen && remeasure) expandedOccupancy = MeasureFilterOccupancy();
            committedOccupancy = filterTargetOpen ? expandedOccupancy : 0;
            filterMotion.StopAnimation("Occupancy");
            filterMotion.InsertScalar("Occupancy", committedOccupancy);
            filterVisual.StopAnimation("Opacity");
            filterVisual.Opacity = filterTargetOpen ? 1 : 0;
            scrollerVisual.Properties.StopAnimation("Translation");
            scrollerVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            resultsClip.StopAnimation("BottomInset");
            filterClip.StopAnimation("BottomInset");
            scrollerVisual.Clip = null;
            filterVisual.Clip = null;
            var top = 4 + committedOccupancy;
            var layoutChanged = Scroller.Margin.Top != top;
            var wasTransitioning = filterCompletion is not null;
            var offset = wasTransitioning ? filterScrollOffset : Scroller.VerticalOffset;
            Scroller.Margin = new Thickness(0, top, 0, 0);
            FilterPanel.Visibility = filterTargetOpen ? Visibility.Visible : Visibility.Collapsed;
            filterInput.SetEnabled(filterTargetOpen);
            resultsInput.SetEnabled(true);
            Motion.SetEntranceSuppressed(Scroller, false);
            if ((layoutChanged || wasTransitioning) && IsLoaded)
            {
                BodyHost.UpdateLayout();
                var clamped = Math.Clamp(offset, 0, Scroller.ScrollableHeight);
                if (Math.Abs(Scroller.VerticalOffset - clamped) > 0.01)
                    Scroller.JumpTo(clamped);
            }
            var completed = filterCompletion;
            filterCompletion = null;
            completed?.TrySetResult();
        }
        finally { settlingFilter = false; }
    }

    private void OnBodySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!disposed) SettleFilter(remeasure: true);
    }

    private void OnFilterSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (disposed || settlingFilter || !ViewModel.FiltersOpen) return;
        var occupancy = e.NewSize.Height + FilterPanel.Margin.Top + FilterPanel.Margin.Bottom;
        if (Math.Abs(occupancy - expandedOccupancy) > 0.5) SettleFilter(remeasure: true);
    }

    internal void RequestSortOpen(bool open) => RequestSortOpen(open, animate: CanAnimate, restoreFocus: true);

    private void RequestSortOpen(bool open, bool animate, bool restoreFocus)
    {
        if (open && (disposed || !active || !IsLoaded || !Motion.IsActive(this))) return;
        if (sortOpen == open)
        {
            if (!animate) SettleSort();
            return;
        }

        var restoreSortFocus = !open && restoreFocus && sortInput.CaptureFocus();
        sortOpen = open;
        var useAnimation = animate && CanAnimate;
        VisualStateManager.GoToState(this, open ? "SortOpen" : "SortClosed", true);
        if (useAnimation) Motion.AnimateRotation(SortChevron, open ? 180f : 0f, open ? Motion.Feedback : Motion.Exit);
        else Motion.SetRotation(SortChevron, open ? 180f : 0f);
        try
        {
            if (open)
            {
                if (SortOptions.Children.Count == 0) ApplySortState();
                AttachSortHandlers();
                SortOptions.Measure(new Size(Math.Max(0, SortMenu.Width - 2), double.PositiveInfinity));
                var rowHeight = (double)Application.Current.Resources["MenuItemHeight"];
                var fallbackHeight = 10 + SortOptions.Children.Count * rowHeight + Math.Max(0, SortOptions.Children.Count - 1) * 2;
                var height = Math.Max(Math.Ceiling(SortOptions.DesiredSize.Height) + 2, fallbackHeight);
                SortMenu.Height = height;
                sortInput.SetEnabled(true);
                _ = sortTransition.OpenAsync(SortMenu.Width, height, opensUp: false, useAnimation);
                if (window.IsActive && SortButton.FocusState != FocusState.Unfocused)
                {
                    SortMenu.UpdateLayout();
                    (SortOptions.Children.FirstOrDefault() as Control)?.Focus(FocusState.Programmatic);
                }
            }
            else
            {
                DetachSortHandlers();
                sortInput.SetEnabled(false);
                if (restoreSortFocus && active && !disposed && IsLoaded && Motion.IsActive(this))
                    SortButton.Focus(FocusState.Programmatic);
                _ = sortTransition.CloseAsync(useAnimation);
            }
        }
        catch
        {
            SettleSort();
            throw;
        }
    }

    private void SettleSort()
    {
        if (!sortOpen) DetachSortHandlers();
        Motion.SetRotation(SortChevron, sortOpen ? 180f : 0f);
        sortInput.SetEnabled(sortOpen);
        sortTransition.Settle(sortOpen);
    }

    private void AttachSortHandlers()
    {
        if (sortEventRoot is not null || XamlRoot?.Content is not UIElement root) return;
        sortEventRoot = root;
        root.AddHandler(PointerPressedEvent, sortRootPointerHandler, true);
        // Dismiss before the Shell's bubbling Escape navigation, even when focus is outside the popup.
        root.AddHandler(PreviewKeyDownEvent, sortKeyHandler, true);
        root.AddHandler(KeyDownEvent, sortKeyHandler, true);
    }

    private void DetachSortHandlers()
    {
        if (sortEventRoot is not { } root) return;
        sortEventRoot = null;
        root.RemoveHandler(PointerPressedEvent, sortRootPointerHandler);
        root.RemoveHandler(PreviewKeyDownEvent, sortKeyHandler);
        root.RemoveHandler(KeyDownEvent, sortKeyHandler);
    }

    private void OnSortRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!sortOpen || e.OriginalSource is not DependencyObject source ||
            PageInputScope.Contains(SortAnchor, source)) return;
        // Never handle an outside press: the same gesture may navigate or open another control.
        RequestSortOpen(false, animate: CanAnimate, restoreFocus: false);
    }

    private void OnSortKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!sortOpen || e.Key != VirtualKey.Escape) return;
        RequestSortOpen(false);
        e.Handled = true;
    }

    private void OnSortButtonClick(object sender, RoutedEventArgs e) => RequestSortOpen(!sortOpen);

    private void OnSortOptionClick(object sender, RoutedEventArgs e)
    {
        if (!sortOpen || sender is not FrameworkElement { Tag: SortOptionViewModel option }) return;
        RequestSortOpen(false);
        // 点当前项只收起，不重新加载结果。
        if (!option.IsSelected) ViewModel.SetSort(option);
    }


    /// <summary>结果仅在 loading/error/empty/items 分支改变时反馈；items→items 保留原网格。</summary>
    private void FadeIn(UIElement element)
    {
        SettleElement(element);
        if (disposed || !CanAnimate || Motion.IsEntranceSuppressed(element)) return;
        Motion.SetEntranceSuppressed(element, true);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        using var easing = Motion.CreateEasing(compositor, Motion.EaseOut);
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        visual.Opacity = 0;
        fade.InsertKeyFrame(1, 1, easing);
        fade.Duration = Motion.Feedback;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        animations.Add(element, batch);
        visual.StartAnimation("Opacity", fade);
        batch.Completed += (_, _) =>
        {
            if (animations.TryGetValue(element, out var current) && ReferenceEquals(current, batch)) SettleElement(element);
        };
        batch.End();
    }

    private void OnChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: FilterChipViewModel chip } toggle) return;
        ViewModel.Toggle(chip);
        toggle.IsChecked = chip.IsChecked;
    }

    private void OnRetryClick(object sender, RoutedEventArgs e) => _ = ViewModel.RetryResultsAsync();
    private void OnRetryFiltersClick(object sender, RoutedEventArgs e) => _ = ViewModel.RefreshFiltersAsync();
    private void OnCancelApplyClick(object sender, RoutedEventArgs e) => ViewModel.CancelApply();
    private void OnLoadMoreClick(object sender, RoutedEventArgs e) => _ = ViewModel.LoadMoreAsync();
    private void OnScrollViewChanged(ScrollView sender, object args) => loader.CheckScroll();
    private void OnGridSizeChanged(object sender, SizeChangedEventArgs e) => loader.Check();

    private enum ResultBranch { Loading, Items, FilteredEmpty, Empty, Error }
}
