using System.Numerics;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Mambo.App.Views.Controls;

/// <summary>
/// 横版卡：卡片行里固定 300×169；网格里由外部给宽度，图片保持 16:9。
/// 右下角快捷播放钮默认隐藏，悬停或键盘聚焦时轻盈浮现。
/// </summary>
public sealed partial class LandscapeCard : CardBase
{
    public static readonly DependencyProperty ShowPlayButtonProperty = DependencyProperty.Register(nameof(ShowPlayButton), typeof(bool), typeof(LandscapeCard),
        new PropertyMetadata(true));
    public static readonly DependencyProperty IsAdaptiveProperty = DependencyProperty.Register(nameof(IsAdaptive), typeof(bool), typeof(LandscapeCard),
        new PropertyMetadata(false, (d, _) => ((LandscapeCard)d).ApplySizing()));

    private static readonly Vector3 HiddenActionScale = new(0.86f, 0.86f, 1f);
    private static readonly Vector3 RemovingScale = new(0.92f, 0.92f, 1f);
    private static double cachedLandscapeWidth;
    private static double cachedLandscapeHeight;
    private bool removing;

    private static (double Width, double Height) BaseSize()
    {
        if (cachedLandscapeWidth <= 0)
        {
            cachedLandscapeWidth = (double)Application.Current.Resources["LandscapeWidth"];
            cachedLandscapeHeight = (double)Application.Current.Resources["LandscapeHeight"];
        }
        return (cachedLandscapeWidth, cachedLandscapeHeight);
    }

    public LandscapeCard()
    {
        InitializeComponent();
        TrackMotion(Layout);
        ApplySizing();
        SetActionVisuals(visible: false, animate: false);
        TrackReveal(Picture, Progress);
        Layout.AddHandler(PointerPressedEvent, new PointerEventHandler(OnPressed), true);
        Layout.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnReleased), true);
        Layout.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnReleased), true);
        Layout.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnCanceled), true);
    }

    public bool ShowPlayButton { get => (bool)GetValue(ShowPlayButtonProperty); set => SetValue(ShowPlayButtonProperty, value); }
    public bool IsAdaptive { get => (bool)GetValue(IsAdaptiveProperty); set => SetValue(IsAdaptiveProperty, value); }

    private void ApplySizing()
    {
        var (baseWidth, _) = BaseSize();
        Width = IsAdaptive ? double.NaN : baseWidth;
        Picture.DecodeWidth = IsAdaptive ? 0 : Width;
        UpdateArtHeight(IsAdaptive ? double.NaN : Width);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // UniformGridLayout 会在深滚动时单独创建、测量、回收第一个条目来估算行高。
        // 必须在测量子树前确定图片高度；等 SizeChanged/Arrange 后再写会反复改变估算。
        if (IsAdaptive) UpdateArtHeight(availableSize.Width);
        return base.MeasureOverride(availableSize);
    }

    /// <summary>播放钮放在图片右下角（距右 10、距底 16），按图片高度直接定位。</summary>
    private void UpdateArtHeight(double width)
    {
        var (_, baseHeight) = BaseSize();
        var height = double.IsFinite(width) && width > 0 ? Math.Round(width * (9d / 16)) : baseHeight;
        if (ArtRow.Height.GridUnitType != GridUnitType.Pixel || ArtRow.Height.Value != height)
            ArtRow.Height = new GridLength(height);
        var margin = new Thickness(0, height - 16 - PlayButtonReveal.Height, 10, 0);
        if (PlayButtonReveal.Margin != margin) PlayButtonReveal.Margin = margin;
    }

    protected override void OnCardReset()
    {
        removing = false;
        Motion.SetOpacity(Layout, 1f);
        Motion.SetScale(Layout, Vector3.One);
    }

    protected override void OnVisualActiveChanged(bool active, bool animate) => SetActionVisuals(active, animate);

    private void SetActionVisuals(bool visible, bool animate)
    {
        SetRevealVisual(PlayButtonReveal, visible && ShowPlayButton && !removing, animate);
        SetRevealVisual(RemoveButtonReveal, visible && Item?.CanRemoveFromRecent == true && !removing, animate);
    }

    private void SetRevealVisual(FrameworkElement? host, bool visible, bool animate)
    {
        if (host is null) return;
        host.IsHitTestVisible = visible;
        var opacity = visible ? 1f : 0f;
        var scale = visible ? Vector3.One : HiddenActionScale;
        if (animate && Motion.AnimationsEnabled && IsLoaded)
        {
            var duration = visible ? Motion.Feedback : Motion.Exit;
            Motion.AnimateOpacity(host, opacity, duration);
            Motion.AnimateScale(host, scale, duration);
        }
        else
        {
            Motion.SetOpacity(host, opacity);
            Motion.SetScale(host, scale);
        }
    }

    private void OnClick(object sender, RoutedEventArgs e)
    {
        if (!removing) HandleClick();
    }

    private async void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (!removing && Item is { } item && CardActions.Current is { } actions) await actions.PlayAsync(item.Id);
    }

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (removing || Item is not { CanRemoveFromRecent: true } item || CardActions.Current is not { } actions) return;
        removing = true;
        SetActionVisuals(visible: false, animate: true);

        // 先发起服务端清零，同时让卡片在原地轻柔缩放淡出；动画结束即乐观移出列表并平滑补位，不阻塞等二次刷新。
        var removeTask = actions.RemoveFromRecentAsync(item.Id);
        if (Motion.AnimationsEnabled && IsLoaded)
        {
            var exit = TimeSpan.FromMilliseconds(160);
            Motion.AnimateOpacity(Layout, 0f, exit);
            Motion.AnimateScale(Layout, RemovingScale, exit);
            await Task.Delay(155);
        }
        else
        {
            Motion.SetOpacity(Layout, 0f);
        }

        actions.NotifyOptimisticRemoval(item.Id);

        var removed = await removeTask;
        if (!removed && ReferenceEquals(Item, item) && IsLoaded)
        {
            removing = false;
            if (Motion.AnimationsEnabled)
            {
                Motion.AnimateOpacity(Layout, 1f, Motion.Feedback);
                Motion.AnimateScale(Layout, Vector3.One, Motion.Feedback);
            }
            else
            {
                Motion.SetOpacity(Layout, 1f);
                Motion.SetScale(Layout, Vector3.One);
            }
            SetActionVisuals(Hovering || IsCardFocused(), animate: true);
        }
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        Hovering = true;
        HandleHover(true);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        // 子元素的离开事件会冒泡上来；指针仍在卡片范围内（例如移到播放钮或移除钮上）时不算离开。
        var point = e.GetCurrentPoint(Layout).Position;
        if (point.X >= 0 && point.Y >= 0 && point.X < Layout.ActualWidth && point.Y < Layout.ActualHeight) return;
        Hovering = false;
        HandleHover(IsCardFocused());
    }

    protected override bool IsCardFocused() => Root is not null &&
        (Root.FocusState == FocusState.Keyboard || PlayButton.FocusState == FocusState.Keyboard || RemoveButton.FocusState == FocusState.Keyboard);
    private void OnFocusChanged(object sender, RoutedEventArgs e) => QueueFocusUpdate();
    private void OnPressed(object sender, PointerRoutedEventArgs e) => HandlePress(true);
    private void OnReleased(object sender, PointerRoutedEventArgs e) => HandlePress(false);
    private void OnCanceled(object sender, PointerRoutedEventArgs e) => HandleCancel();
}
