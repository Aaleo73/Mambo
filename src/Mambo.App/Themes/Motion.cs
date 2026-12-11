using System.Globalization;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace Mambo.App.Themes;

/// <summary>读取 Tokens.xaml 的动效 token，供 Composition 动画使用；系统关闭动画时一律瞬间完成。</summary>
public static class Motion
{
    private static readonly UISettings Settings = new();
    private static readonly Dictionary<string, TimeSpan> Durations = [];
    private static readonly Dictionary<string, (Vector2, Vector2)> Splines = [];

    public static bool AnimationsEnabled => Settings.AnimationsEnabled;
    internal static long ActivityVersion { get; private set; }

    public static TimeSpan Press => Duration("MotionPressDuration");
    public static TimeSpan Exit => Duration("MotionExitDuration");
    public static TimeSpan Feedback => Duration("MotionFeedbackDuration");
    public static TimeSpan Content => Duration("MotionContentDuration");
    public static TimeSpan Image => Duration("MotionImageDuration");
    public static TimeSpan Mode => Duration("MotionModeDuration");

    public static (Vector2 P1, Vector2 P2) EaseOut => Spline("MotionEaseOutKeySpline");
    public static (Vector2 P1, Vector2 P2) EaseIn => Spline("MotionEaseInKeySpline");
    public static (Vector2 P1, Vector2 P2) Symmetric => Spline("MotionSymmetricKeySpline");

    private static readonly DependencyProperty EntranceSuppressedProperty = DependencyProperty.RegisterAttached(
        "EntranceSuppressed", typeof(bool), typeof(Motion), new PropertyMetadata(false));
    private static readonly DependencyProperty InactiveProperty = DependencyProperty.RegisterAttached(
        "Inactive", typeof(bool), typeof(Motion), new PropertyMetadata(false));

    internal static bool IsEntranceSuppressed(DependencyObject element) => HasAncestorFlag(element, EntranceSuppressedProperty);
    internal static bool IsActive(DependencyObject element) => !HasAncestorFlag(element, InactiveProperty);

    internal static void SetEntranceSuppressed(DependencyObject root, bool suppressed)
    {
        if ((bool)root.GetValue(EntranceSuppressedProperty) == suppressed) return;
        root.SetValue(EntranceSuppressedProperty, suppressed);
        if (suppressed)
        {
            if (root is IMotionParticipant participant) participant.SettleMotion();
            SettleDescendants(root);
        }
    }

    internal static void SetActive(DependencyObject root, bool active)
    {
        if ((bool)root.GetValue(InactiveProperty) == !active) return;
        ActivityVersion++;
        root.SetValue(InactiveProperty, !active);
        if (!active)
        {
            if (root is IMotionParticipant participant) participant.SettleMotion();
            SettleDescendants(root);
        }
    }

    // Only traverse realized children at ownership/lifecycle boundaries, never on animation frames.
    internal static void SettleDescendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is IMotionParticipant participant) participant.SettleMotion();
            SettleDescendants(child);
        }
    }

    private static bool HasAncestorFlag(DependencyObject element, DependencyProperty property)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if ((bool)current.GetValue(property)) return true;
        return false;
    }

    /// <summary>
    /// 绕元素中心把缩放动画到目标值；只给终点，方向中途改变时从当前呈现的值接着走。
    /// 写的是元素的交接 Visual，和 PopupTransition、CardMotion 一样：动画结束后的值会留在 Visual 上。
    /// 不要改用 UIElement.StartAnimation：那样动画结束后 XAML 会把属性的原值写回去，选中态过一会儿就消失。
    /// 元素上不能有 XAML 的 OpacityTransition / ScaleTransition，否则取交接 Visual 会被拒绝。
    /// </summary>
    internal static void AnimateScale(FrameworkElement element, Vector3 target, TimeSpan duration)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = new Vector3((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
        var compositor = visual.Compositor;
        using var easing = CreateEasing(compositor, EaseOut);
        using var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(1, target, easing);
        animation.Duration = duration;
        visual.StartAnimation("Scale", animation);
    }

    /// <summary>停掉缩放动画并直接落到目标值。</summary>
    internal static void SetScale(FrameworkElement element, Vector3 target)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = new Vector3((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
        visual.StopAnimation("Scale");
        visual.Scale = target;
    }

    /// <summary>把元素交接 Visual 的透明度动画到目标值；元素自己的 Opacity 属性保持 1。</summary>
    internal static void AnimateOpacity(FrameworkElement element, float target, TimeSpan duration)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        using var easing = CreateEasing(compositor, EaseOut);
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(1, target, easing);
        animation.Duration = duration;
        visual.StartAnimation("Opacity", animation);
    }

    /// <summary>停掉透明度动画并直接落到目标值。</summary>
    internal static void SetOpacity(FrameworkElement element, float target)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.Opacity = target;
    }

    /// <summary>绕元素中心把角度动画到目标值，供下拉箭头平滑旋转使用。</summary>
    internal static void AnimateRotation(FrameworkElement element, float targetDegrees, TimeSpan duration)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var width = element.ActualWidth > 0 ? element.ActualWidth : element.Width;
        var height = element.ActualHeight > 0 ? element.ActualHeight : element.Height;
        visual.CenterPoint = new Vector3((float)width / 2, (float)height / 2, 0);
        visual.RotationAxis = Vector3.UnitZ;
        var compositor = visual.Compositor;
        using var easing = CreateEasing(compositor, EaseOut);
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(1, targetDegrees, easing);
        animation.Duration = duration;
        visual.StartAnimation("RotationAngleInDegrees", animation);
    }

    /// <summary>停掉旋转动画并直接落到目标角度。</summary>
    internal static void SetRotation(FrameworkElement element, float targetDegrees)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var width = element.ActualWidth > 0 ? element.ActualWidth : element.Width;
        var height = element.ActualHeight > 0 ? element.ActualHeight : element.Height;
        visual.CenterPoint = new Vector3((float)width / 2, (float)height / 2, 0);
        visual.RotationAxis = Vector3.UnitZ;
        visual.StopAnimation("RotationAngleInDegrees");
        visual.RotationAngleInDegrees = targetDegrees;
    }

    public static CubicBezierEasingFunction CreateEasing(Compositor compositor, (Vector2 P1, Vector2 P2) spline)
    {
        ArgumentNullException.ThrowIfNull(compositor);
        return compositor.CreateCubicBezierEasingFunction(spline.P1, spline.P2);
    }

    private static TimeSpan Duration(string key)
    {
        if (!Durations.TryGetValue(key, out var value))
        {
            value = TimeSpan.Parse((string)Application.Current.Resources[key], CultureInfo.InvariantCulture);
            Durations[key] = value;
        }
        return value;
    }

    private static (Vector2, Vector2) Spline(string key)
    {
        if (!Splines.TryGetValue(key, out var value))
        {
            var p = ((string)Application.Current.Resources[key]).Split(',').Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            value = (new Vector2(p[0], p[1]), new Vector2(p[2], p[3]));
            Splines[key] = value;
        }
        return value;
    }
}

internal interface IMotionParticipant
{
    void SettleMotion();
}
