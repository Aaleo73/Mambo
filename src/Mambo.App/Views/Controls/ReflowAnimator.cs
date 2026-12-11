using System.Numerics;
using Mambo.App.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace Mambo.App.Views.Controls;

/// <summary>
/// 卡片移除后的 GPU FLIP 补位动效：
/// 移除前快照当前已实现卡片在容器内的坐标，在下一次 LayoutUpdated 同帧把发生位移的兄弟卡片
/// 通过合成层 Translation 从旧位置平滑滑到新位置，不触碰 CardBase 内部 Layout 的悬停上浮动画。
/// </summary>
internal sealed class ReflowAnimator : IDisposable
{
    private readonly ItemsRepeater repeater;
    private readonly Func<int> itemCount;
    private readonly Dictionary<string, Point> snapshot = new(StringComparer.Ordinal);
    private bool armed;
    private bool disposed;

    public ReflowAnimator(ItemsRepeater repeater, Func<int> itemCount)
    {
        ArgumentNullException.ThrowIfNull(repeater);
        ArgumentNullException.ThrowIfNull(itemCount);
        this.repeater = repeater;
        this.itemCount = itemCount;
    }

    public void Capture()
    {
        if (disposed || !repeater.IsLoaded || !Motion.AnimationsEnabled || !Motion.IsActive(repeater) || Motion.IsEntranceSuppressed(repeater))
            return;

        snapshot.Clear();
        var count = itemCount();
        for (var i = 0; i < count; i++)
        {
            if (repeater.TryGetElement(i) is not CardBase { Item: { } model, IsLoaded: true } card) continue;
            if (TryOrigin(card, out var origin)) snapshot[model.Id] = origin;
        }
        if (snapshot.Count == 0) return;

        if (!armed)
        {
            armed = true;
            repeater.LayoutUpdated += OnLayoutUpdated;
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
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Cancel();
    }

    private void OnLayoutUpdated(object? sender, object e)
    {
        armed = false;
        repeater.LayoutUpdated -= OnLayoutUpdated;
        if (disposed || snapshot.Count == 0 || !repeater.IsLoaded || !Motion.AnimationsEnabled || !Motion.IsActive(repeater))
        {
            snapshot.Clear();
            return;
        }

        var count = itemCount();
        for (var i = 0; i < count; i++)
        {
            if (repeater.TryGetElement(i) is not CardBase { Item: { } model, IsLoaded: true } card) continue;
            if (!snapshot.TryGetValue(model.Id, out var oldOrigin)) continue;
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
        }

        snapshot.Clear();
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
