using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Mambo.App.Themes;

/// <summary>
/// 选中态的进退场：挂在 RadioButton 模板里只在选中时出现的元素上。
/// <c>Fade</c> 只淡入淡出（选中底色）；<c>Grow</c> 还会从中间向两头长出来、取消时缩回去（选中指示条）。
/// 这些元素的显隐完全由这里驱动：模板里不要给它们写 Opacity，视觉状态也不要设它们的 Opacity，
/// 更不要加 XAML 的 OpacityTransition（会让视觉状态撤销后透明度回不去，并且取不到交接 Visual）。
/// </summary>
/// <remarks>
/// 不保存任何以托管对象为键的状态。ItemsRepeater 模板里的元素没有别的托管引用，包装对象会被回收，
/// 事件再来时 sender 是一个新的包装对象，用 ConditionalWeakTable 记下的对应关系就找不到了
/// （媒体库导航项选中后不显示就是这个原因）。所以"是否已订阅"记在元素自己的附加属性上，
/// 指示元素每次都从 RadioButton 往下找。
/// </remarks>
public static partial class CheckMotion
{
    private const float Collapsed = 0.2f;
    private const int SearchDepth = 4;

    public static readonly DependencyProperty ModeProperty = DependencyProperty.RegisterAttached(
        "Mode", typeof(string), typeof(CheckMotion), new PropertyMetadata(null, OnChanged));
    private static readonly DependencyProperty SubscribedProperty = DependencyProperty.RegisterAttached(
        "Subscribed", typeof(bool), typeof(CheckMotion), new PropertyMetadata(false));

    public static string? GetMode(DependencyObject element) => (string?)element.GetValue(ModeProperty);
    public static void SetMode(DependencyObject element, string? value) => element.SetValue(ModeProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement indicator || e.NewValue is not string) return;
        if (e.OldValue is null)
        {
            indicator.Loaded += OnLoaded;
            // 元素自己的 Opacity 保持 1，隐藏靠交接 Visual；加载前先藏起来，免得闪一帧。
            Motion.SetOpacity(indicator, 0);
        }
        if (indicator.IsLoaded) Attach(indicator);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e) => Attach((FrameworkElement)sender);

    /// <summary>订阅所属 RadioButton 的选中变化（只订阅一次，处理器是静态方法，不随 Unloaded 撤销），并按当前状态落位。</summary>
    private static void Attach(FrameworkElement indicator)
    {
        DependencyObject? current = indicator;
        while (current is not null and not ToggleButton) current = VisualTreeHelper.GetParent(current);
        if (current is not ToggleButton owner) return;
        if (!(bool)owner.GetValue(SubscribedProperty))
        {
            owner.SetValue(SubscribedProperty, true);
            owner.Checked += OnToggled;
            owner.Unchecked += OnToggled;
        }
        Apply(indicator, owner.IsChecked == true, animate: false);
    }

    private static void OnToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton owner) Visit(owner, owner.IsChecked == true, SearchDepth);
    }

    private static void Visit(DependencyObject parent, bool shown, int depth)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is FrameworkElement element && GetMode(element) is not null) Apply(element, shown, animate: true);
            else if (depth > 1) Visit(child, shown, depth - 1);
        }
    }

    private static void Apply(FrameworkElement indicator, bool shown, bool animate)
    {
        var grow = GetMode(indicator) == "Grow";
        var scale = new Vector3(1, shown || !grow ? 1 : Collapsed, 1);
        var opacity = shown ? 1f : 0f;
        if (!animate || !indicator.IsLoaded || !Motion.AnimationsEnabled || !Motion.IsActive(indicator) || Motion.IsEntranceSuppressed(indicator))
        {
            Motion.SetOpacity(indicator, opacity);
            if (grow) Motion.SetScale(indicator, scale);
            return;
        }
        Motion.AnimateOpacity(indicator, opacity, shown ? Motion.Feedback : Motion.Exit);
        if (grow) Motion.AnimateScale(indicator, scale, Motion.Content);
    }
}
