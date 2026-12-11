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

    private static readonly Vector3 HiddenPlayScale = new(0.86f, 0.86f, 1f);
    private static double cachedLandscapeWidth;
    private static double cachedLandscapeHeight;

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
        SetPlayButtonVisual(visible: false, animate: false);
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

    protected override void OnVisualActiveChanged(bool active, bool animate) => SetPlayButtonVisual(active, animate);

    private void SetPlayButtonVisual(bool visible, bool animate)
    {
        if (PlayButtonReveal is null) return;
        PlayButtonReveal.IsHitTestVisible = visible;
        var opacity = visible ? 1f : 0f;
        var scale = visible ? Vector3.One : HiddenPlayScale;
        if (animate && Motion.AnimationsEnabled && IsLoaded)
        {
            var duration = visible ? Motion.Feedback : Motion.Exit;
            Motion.AnimateOpacity(PlayButtonReveal, opacity, duration);
            Motion.AnimateScale(PlayButtonReveal, scale, duration);
        }
        else
        {
            Motion.SetOpacity(PlayButtonReveal, opacity);
            Motion.SetScale(PlayButtonReveal, scale);
        }
    }

    private void OnClick(object sender, RoutedEventArgs e) => HandleClick();

    private async void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (Item is { } item && CardActions.Current is { } actions) await actions.PlayAsync(item.Id);
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        Hovering = true;
        HandleHover(true);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        // 子元素的离开事件会冒泡上来；指针仍在卡片范围内（例如移到播放钮上）时不算离开。
        var point = e.GetCurrentPoint(Layout).Position;
        if (point.X >= 0 && point.Y >= 0 && point.X < Layout.ActualWidth && point.Y < Layout.ActualHeight) return;
        Hovering = false;
        HandleHover(IsCardFocused());
    }

    protected override bool IsCardFocused() => Root is not null && (Root.FocusState == FocusState.Keyboard || PlayButton.FocusState == FocusState.Keyboard);
    private void OnFocusChanged(object sender, RoutedEventArgs e) => QueueFocusUpdate();
    private void OnPressed(object sender, PointerRoutedEventArgs e) => HandlePress(true);
    private void OnReleased(object sender, PointerRoutedEventArgs e) => HandlePress(false);
    private void OnCanceled(object sender, PointerRoutedEventArgs e) => HandleCancel();
}
