using System.ComponentModel;
using Mambo.App.ViewModels;
using Mambo.App.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mambo.App.Views.Controls;

/// <summary>首页的一行卡片；滚动、拖动和箭头的行为见 <see cref="RailScroller"/>。</summary>
public sealed partial class CardRail : UserControl, IMotionParticipant, IDisposable
{
    public static readonly DependencyProperty RailProperty = DependencyProperty.Register(nameof(Rail), typeof(RailViewModel), typeof(CardRail),
        new PropertyMetadata(null, (d, _) => ((CardRail)d).OnRailChanged()));

    private static readonly ScrollingScrollOptions Instant = new(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore);
    private static readonly ScrollingScrollOptions Animated = new(ScrollingAnimationMode.Enabled, ScrollingSnapPointsMode.Ignore);
    private readonly RailScroller rail;
    private readonly ReflowAnimator reflow;
    private RailViewModel? subscribedRail;
    private bool? layoutLandscape;
    private bool filling;
    private bool disposed;
    internal RailScroller RailInteraction => rail;

    public CardRail()
    {
        InitializeComponent();
        rail = new RailScroller(Scroller, () => Scroller.HorizontalOffset, () => Scroller.ScrollableWidth, () => Scroller.ViewportWidth,
            (offset, animate) => Scroller.ScrollTo(offset, 0, animate && Motion.AnimationsEnabled ? Animated : Instant));
        reflow = new ReflowAnimator(Repeater);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    public RailViewModel? Rail { get => (RailViewModel?)GetValue(RailProperty); set => SetValue(RailProperty, value); }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (disposed) return;
        rail.Attach();
        ScheduleCards();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopFilling();
        rail.Detach();
        reflow.Cancel();
    }

    void IMotionParticipant.SettleMotion()
    {
        rail.Stop();
        reflow.Cancel();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopFilling();
        if (subscribedRail is not null)
        {
            subscribedRail.BeforeItemsShift -= reflow.Capture;
            subscribedRail.PropertyChanged -= OnRailPropertyChanged;
            subscribedRail = null;
        }
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        SizeChanged -= OnSizeChanged;
        rail.Dispose();
        reflow.Dispose();
        Scroller.ViewChanged -= OnViewChanged;
        Scroller.ExtentChanged -= OnExtentChanged;
        Scroller.SizeChanged -= OnScrollerSizeChanged;
    }

    private void OnRailChanged()
    {
        StopFilling();
        if (subscribedRail is not null)
        {
            subscribedRail.BeforeItemsShift -= reflow.Capture;
            subscribedRail.PropertyChanged -= OnRailPropertyChanged;
            if (rail.IsPressed || rail.IsGliding || Scroller.State != ScrollingInteractionState.Idle) rail.Stop();
            reflow.Cancel();
            if (Scroller.HorizontalOffset > 0) Scroller.ScrollTo(0, 0, Instant);
        }
        subscribedRail = Rail;
        if (Rail is not { } model) return;
        model.BeforeItemsShift += reflow.Capture;
        model.PropertyChanged += OnRailPropertyChanged;
        if (layoutLandscape != model.IsLandscape)
        {
            layoutLandscape = model.IsLandscape;
            Skeleton.Children.Clear();
            Repeater.ItemTemplate = XamlResources.Template(Resources, model.IsLandscape ? "LandscapeTemplate" : "PosterTemplate");
            var resources = Application.Current.Resources;
            var art = model.IsLandscape ? CardArtSize.Wide : CardArtSize.Poster;
            rail.Pitch = art.Width + (double)resources["RailSpacing"];
            var margin = (Thickness)resources["CardCopyMargin"];
            var copy = (double)resources[model.IsLandscape ? "LandscapeCopyHeight" : "PosterCopyHeight"];
            // 初次测量就占好整行，骨架和真卡同高。上下各 8，另留 2 DIP 给缩放取整。
            Scroller.Height = art.Height + margin.Top + copy + margin.Bottom + 18;
            Skeleton.Height = Scroller.Height + Scroller.Margin.Top;
        }
        EnsureLoadingSkeleton(model);
        ScheduleCards();
    }

    private void OnRailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RailViewModel.IsLoading) && sender is RailViewModel model) EnsureLoadingSkeleton(model);
        if (e.PropertyName == nameof(RailViewModel.HasItems)) ScheduleCards();
    }

    private void ScheduleCards()
    {
        if (filling || !rail.IsAttached || subscribedRail is not { HasPendingCards: true }) return;
        filling = true;
        CompositionTarget.Rendering += OnFillFrame;
    }

    private void OnFillFrame(object? sender, object args)
    {
        subscribedRail?.AppendInitialBatch();
        if (subscribedRail is not { HasPendingCards: true }) StopFilling();
    }

    private void StopFilling()
    {
        if (!filling) return;
        filling = false;
        CompositionTarget.Rendering -= OnFillFrame;
    }

    private void EnsureLoadingSkeleton(RailViewModel model)
    {
        if (!model.IsLoading) return;
        CardSkeleton.FitRail(Skeleton, ActualWidth, model.IsLandscape);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (Rail is { IsLoading: true } model) EnsureLoadingSkeleton(model);
    }

    private void OnViewChanged(ScrollView sender, object args) => UpdateArrows();
    private void OnExtentChanged(ScrollView sender, object args) => UpdateArrows();
    private void OnScrollerSizeChanged(object sender, SizeChangedEventArgs e) => UpdateArrows();
    private void UpdateArrows() => rail.UpdateArrows(Arrows, LeftArrow, RightArrow);

    private void OnLeftClick(object sender, RoutedEventArgs e) => rail.Page(-1);
    private void OnRightClick(object sender, RoutedEventArgs e) => rail.Page(1);
    private void OnLinkClick(object sender, RoutedEventArgs e) => Rail?.OpenLink();
    private void OnRetryClick(object sender, RoutedEventArgs e) => Rail?.Retry();
}
