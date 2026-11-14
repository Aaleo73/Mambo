using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace Mambo.App.Themes;

/// <summary>
/// 按压反馈：按下时绕中心缩小一点，松开弹回；可选在悬停时略微放大。
/// 用样式的 Setter 挂在控件本身上（<c>&lt;Setter Property="themes:PressMotion.Scale" Value="0.97"/&gt;</c>），
/// 只动合成层的缩放，不改布局。系统关闭动画、窗口失活或处于转场中时不缩放。
/// 不能挂在模板里的子元素上：按钮按下后会捕获指针，松开和失去捕获的事件只发给按钮自己，
/// 模板里的元素收不到，就会一直停在按下的大小。
/// </summary>
/// <remarks>
/// 按下、悬停这些状态记在元素自己的附加属性上，不用以托管对象为键的表：
/// 模板里的元素没有别的托管引用，包装对象被回收后事件的 sender 是新的包装对象，表里就查不到了。
/// </remarks>
public static partial class PressMotion
{
    public static readonly DependencyProperty ScaleProperty = DependencyProperty.RegisterAttached(
        "Scale", typeof(double), typeof(PressMotion), new PropertyMetadata(1d, OnChanged));
    public static readonly DependencyProperty HoverScaleProperty = DependencyProperty.RegisterAttached(
        "HoverScale", typeof(double), typeof(PressMotion), new PropertyMetadata(1d, OnChanged));
    private static readonly DependencyProperty HookedProperty = DependencyProperty.RegisterAttached(
        "Hooked", typeof(bool), typeof(PressMotion), new PropertyMetadata(false));
    private static readonly DependencyProperty PressedProperty = DependencyProperty.RegisterAttached(
        "Pressed", typeof(bool), typeof(PressMotion), new PropertyMetadata(false));
    private static readonly DependencyProperty HoveringProperty = DependencyProperty.RegisterAttached(
        "Hovering", typeof(bool), typeof(PressMotion), new PropertyMetadata(false));

    public static double GetScale(DependencyObject element) => (double)element.GetValue(ScaleProperty);
    public static void SetScale(DependencyObject element, double value) => element.SetValue(ScaleProperty, value);
    public static double GetHoverScale(DependencyObject element) => (double)element.GetValue(HoverScaleProperty);
    public static void SetHoverScale(DependencyObject element, double value) => element.SetValue(HoverScaleProperty, value);

    private static readonly PointerEventHandler PressedHandler = (sender, _) => Update(sender, pressed: true, hovering: null, Motion.Press);
    private static readonly PointerEventHandler ReleasedHandler = (sender, _) => Update(sender, pressed: false, hovering: null, Motion.Content);
    private static readonly PointerEventHandler EnteredHandler = (sender, _) => Update(sender, pressed: null, hovering: true, Motion.Feedback);
    private static readonly PointerEventHandler ExitedHandler = (sender, _) => Update(sender, pressed: false, hovering: false, Motion.Feedback);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || (bool)element.GetValue(HookedProperty)) return;
        element.SetValue(HookedProperty, true);
        // 按钮会把指针事件标记为已处理，所以要连已处理的一起听。
        element.AddHandler(UIElement.PointerPressedEvent, PressedHandler, true);
        element.AddHandler(UIElement.PointerReleasedEvent, ReleasedHandler, true);
        element.AddHandler(UIElement.PointerCaptureLostEvent, ReleasedHandler, true);
        element.AddHandler(UIElement.PointerCanceledEvent, ReleasedHandler, true);
        element.AddHandler(UIElement.PointerEnteredEvent, EnteredHandler, true);
        element.AddHandler(UIElement.PointerExitedEvent, ExitedHandler, true);
        element.Unloaded += OnUnloaded;
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        element.SetValue(PressedProperty, false);
        element.SetValue(HoveringProperty, false);
        Motion.SetScale(element, Vector3.One);
    }

    private static void Update(object sender, bool? pressed, bool? hovering, TimeSpan duration)
    {
        if (sender is not FrameworkElement element) return;
        var before = Target(element);
        if (pressed is { } down) element.SetValue(PressedProperty, down);
        if (hovering is { } over) element.SetValue(HoveringProperty, over);
        var target = Target(element);
        if (target == before) return;

        if (!Motion.AnimationsEnabled || !Motion.IsActive(element) || Motion.IsEntranceSuppressed(element))
            Motion.SetScale(element, Vector3.One);
        else
            Motion.AnimateScale(element, new Vector3(target, target, 1), duration);
    }

    private static float Target(FrameworkElement element) =>
        (bool)element.GetValue(PressedProperty) ? (float)GetScale(element)
        : (bool)element.GetValue(HoveringProperty) ? (float)GetHoverScale(element) : 1f;
}
