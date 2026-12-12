using System.Numerics;
using Mambo.App.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace Mambo.App.Views.Controls;

/// <summary>
/// 分段选择：一条轨道里等宽排列几个 RadioButton，选中的那个下面垫一块滑块，切换时滑块滑过去。
/// 轨道和滑块是面板自己加的前两个子元素，外观取自 SegmentTrackStyle / SegmentThumbStyle。
/// </summary>
public sealed partial class SegmentGroup : Panel, IMotionParticipant
{
    private const double Inset = 3;
    private readonly Border track;
    private readonly Border thumb;
    private readonly List<RadioButton> hooked = [];
    private double cell;
    private double placedCell;
    private int placed = -1;

    public SegmentGroup()
    {
        var resources = Application.Current.Resources;
        track = new Border { Style = XamlResources.Style(resources, "SegmentTrackStyle"), IsHitTestVisible = false };
        thumb = new Border { Style = XamlResources.Style(resources, "SegmentThumbStyle"), IsHitTestVisible = false, Opacity = 0 };
        AutomationProperties.SetAccessibilityView(track, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(thumb, AccessibilityView.Raw);
        Children.Add(track);
        Children.Add(thumb);
        ElementCompositionPreview.SetIsTranslationEnabled(thumb, true);
        HorizontalAlignment = HorizontalAlignment.Left;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private IEnumerable<RadioButton> Items => Children.OfType<RadioButton>();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Unhook();
        foreach (var item in Items)
        {
            item.Checked += OnChecked;
            hooked.Add(item);
        }
        Place(animate: false);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Unhook();
        placed = -1;
    }

    private void Unhook()
    {
        foreach (var item in hooked) item.Checked -= OnChecked;
        hooked.Clear();
    }

    private void OnChecked(object sender, RoutedEventArgs e) => Place(animate: true);

    void IMotionParticipant.SettleMotion() => Place(animate: false);

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0, height = 0;
        var count = 0;
        foreach (var item in Items)
        {
            item.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            width = Math.Max(width, item.DesiredSize.Width);
            height = Math.Max(height, item.DesiredSize.Height);
            count++;
        }
        cell = Math.Ceiling(width);
        var size = new Size(count * cell + Inset * 2, height + Inset * 2);
        track.Measure(size);
        thumb.Measure(new Size(cell, height));
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var height = Math.Max(0, finalSize.Height - Inset * 2);
        track.Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
        thumb.Arrange(new Rect(Inset, Inset, cell, height));
        var index = 0;
        foreach (var item in Items) item.Arrange(new Rect(Inset + index++ * cell, Inset, cell, height));
        // 首次排版或格宽变了（字体、缩放）时滑块直接落到位；格宽没变就不打断正在滑动的动画。
        if (placed < 0 || cell != placedCell) Place(animate: false);
        return finalSize;
    }

    private void Place(bool animate)
    {
        var index = 0;
        var selected = -1;
        foreach (var item in Items)
        {
            if (item.IsChecked == true) selected = index;
            index++;
        }
        thumb.Opacity = selected < 0 ? 0 : 1;
        if (selected < 0 || cell <= 0) { placed = -1; return; }

        var visual = ElementCompositionPreview.GetElementVisual(thumb);
        var target = new Vector3((float)(selected * cell), 0, 0);
        var move = animate && placed >= 0 && placed != selected && IsLoaded &&
            Motion.AnimationsEnabled && Motion.IsActive(this) && !Motion.IsEntranceSuppressed(this);
        placed = selected;
        placedCell = cell;
        if (!move)
        {
            visual.Properties.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", target);
            return;
        }
        var compositor = visual.Compositor;
        using var easing = Motion.CreateEasing(compositor, Motion.EaseOut);
        using var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(1, target, easing);
        animation.Duration = Motion.Content;
        visual.Properties.StartAnimation("Translation", animation);
    }
}
