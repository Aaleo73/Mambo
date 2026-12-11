using Microsoft.UI.Xaml;

namespace Mambo.App.Themes;

/// <summary>
/// 选中态元素的初始隐藏标记：挂在由外层宿主（如 <c>SidebarView</c> 液滴滑移层）托管可见性的模板子元素上。
/// 元素自身保留 <c>Opacity=1</c>，加载前即通过交接 Visual 置为 0，避免首次布局闪烁；
/// 切勿对这类元素叠加 XAML <c>OpacityTransition</c> 或视觉状态 Opacity Setter。
/// </summary>
public static partial class CheckMotion
{
    public static readonly DependencyProperty ModeProperty = DependencyProperty.RegisterAttached(
        "Mode", typeof(string), typeof(CheckMotion), new PropertyMetadata(null, OnChanged));

    public static string? GetMode(DependencyObject element) => (string?)element.GetValue(ModeProperty);
    public static void SetMode(DependencyObject element, string? value) => element.SetValue(ModeProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement indicator && e.OldValue is null && e.NewValue is string)
            Motion.SetOpacity(indicator, 0);
    }
}
