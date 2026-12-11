using System.Numerics;
using Mambo.App.Themes;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Mambo.App.Views.Controls;

/// <summary>Card feedback: hover/focus −4 DIP, press −2 DIP, release with Feedback/EaseOut. Rails keep 8 DIP of headroom above the cards.</summary>
internal sealed class CardMotion(UIElement target)
{
    private const float HoverLift = -4;
    private const float PressLift = -2;

    private Visual? visual;
    internal UIElement Target { get; } = target;

    public void Lift(bool up) => Move(up ? HoverLift : 0, Motion.Feedback);

    public void Press(bool pressed, bool hovering) =>
        Move(pressed ? PressLift : hovering ? HoverLift : 0, pressed ? Motion.Press : Motion.Feedback);

    public void Reset()
    {
        // 大多数滚过的卡片从未悬停，换绑和离页时无需为它们取得交接 Visual。
        if (visual is null) return;
        visual.Properties.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        visual = null;
    }

    private void Move(float y, TimeSpan duration)
    {
        if (!Motion.AnimationsEnabled || !Motion.IsActive(Target) || Motion.IsEntranceSuppressed(Target))
        {
            Reset();
            return;
        }
        if (visual is null)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(Target, true);
            visual = ElementCompositionPreview.GetElementVisual(Target);
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        var compositor = visual.Compositor;
        using var animation = compositor.CreateVector3KeyFrameAnimation();
        using var easing = Motion.CreateEasing(compositor, Motion.EaseOut);
        animation.InsertKeyFrame(1, new Vector3(0, y, 0), easing);
        animation.Duration = duration;
        visual.Properties.StartAnimation("Translation", animation);
    }
}
