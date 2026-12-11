using System.Numerics;
using Mambo.App.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Mambo.App.Views.Controls;

/// <summary>
/// 修改网格前快照当前已实现卡片在容器内的坐标，在下一次 LayoutUpdated 同帧把发生位移的卡片
/// 通过合成层 Translation 从旧位置平滑滑到新位置，不触碰 CardBase 内部 Layout 的悬停上浮动画。
/// </summary>
internal sealed class ReflowAnimator : IDisposable
{
    private readonly ItemsRepeater repeater;
    private readonly Dictionary<string, Point> snapshot = new(StringComparer.Ordinal);
    private readonly HashSet<CardBase> translated = [];
    private bool armed;
    private bool disposed;

    public ReflowAnimator(ItemsRepeater repeater)
    {
        ArgumentNullException.ThrowIfNull(repeater);
        this.repeater = repeater;
        repeater.ElementClearing += OnElementClearing;
    }

    public void Capture()
    {
        if (armed || !CanAnimate) return;

        foreach (var card in RealizedCards())
        {
            if (card.Item is { } model && TryOrigin(card, out var origin)) snapshot[model.Id] = origin;
        }
        if (snapshot.Count == 0) return;

        ResetTranslations();
        armed = true;
        repeater.LayoutUpdated += OnLayoutUpdated;
    }

    private bool CanAnimate => !disposed && repeater.IsLoaded && Motion.AnimationsEnabled && Motion.IsActive(repeater)
        && !Motion.IsEntranceSuppressed(repeater);

    private IEnumerable<CardBase> RealizedCards()
    {
        var count = VisualTreeHelper.GetChildrenCount(repeater);
        for (var i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(repeater, i) is CardBase { IsLoaded: true } card && repeater.GetElementIndex(card) >= 0)
                yield return card;
        }
    }

    public void Cancel()
    {
        if (armed)
        {
            armed = false;
            repeater.LayoutUpdated -= OnLayoutUpdated;
        }
        snapshot.Clear();
        ResetTranslations();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        repeater.ElementClearing -= OnElementClearing;
        Cancel();
    }

    private void OnLayoutUpdated(object? sender, object e)
    {
        armed = false;
        repeater.LayoutUpdated -= OnLayoutUpdated;
        if (!CanAnimate)
        {
            snapshot.Clear();
            return;
        }

        foreach (var card in RealizedCards())
        {
            if (card.Item is not { } model || !snapshot.TryGetValue(model.Id, out var oldOrigin)) continue;
            if (!TryOrigin(card, out var newOrigin)) continue;

            var dx = oldOrigin.X - newOrigin.X;
            var dy = oldOrigin.Y - newOrigin.Y;
            if (Math.Abs(dx) < 1 && Math.Abs(dy) < 1) continue;
            if (Math.Abs(dx) > 1800 || Math.Abs(dy) > 1200) continue;

            ElementCompositionPreview.SetIsTranslationEnabled(card, true);
            var visual = ElementCompositionPreview.GetElementVisual(card);
            var compositor = visual.Compositor;
            using var ease = Motion.CreateEasing(compositor, Motion.EaseOut);
            using var move = compositor.CreateVector3KeyFrameAnimation();
            move.Duration = TimeSpan.FromMilliseconds(260);
            move.InsertKeyFrame(0f, new Vector3((float)dx, (float)dy, 0));
            move.InsertKeyFrame(1f, Vector3.Zero, ease);
            visual.Properties.StartAnimation("Translation", move);
            translated.Add(card);
        }

        snapshot.Clear();
    }

    private void OnElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (translated.Count > 0 && args.Element is CardBase card && translated.Remove(card)) ResetTranslation(card);
    }

    private void ResetTranslations()
    {
        foreach (var card in translated) ResetTranslation(card);
        translated.Clear();
    }

    private static void ResetTranslation(CardBase card)
    {
        var properties = ElementCompositionPreview.GetElementVisual(card).Properties;
        properties.StopAnimation("Translation");
        properties.InsertVector3("Translation", Vector3.Zero);
    }

    private bool TryOrigin(UIElement element, out Point origin)
    {
        origin = default;
        try
        {
            origin = element.TransformToVisual(repeater).TransformPoint(new Point(0, 0));
            return double.IsFinite(origin.X) && double.IsFinite(origin.Y);
        }
        catch
        {
            return false;
        }
    }
}
