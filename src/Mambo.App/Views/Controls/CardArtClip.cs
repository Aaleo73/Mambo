using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Mambo.App.Views.Controls;

/// <summary>底色、图片和叠层共用一次圆角裁剪，避免滚动时逐层合成圆角蒙版。</summary>
internal static class CardArtClip
{
    public static void Attach(FrameworkElement art, CornerRadius corners)
    {
        var visual = ElementCompositionPreview.GetElementVisual(art);
        var clip = visual.Compositor.CreateRectangleClip();
        clip.TopLeftRadius = new Vector2((float)corners.TopLeft);
        clip.TopRightRadius = new Vector2((float)corners.TopRight);
        clip.BottomLeftRadius = new Vector2((float)corners.BottomLeft);
        clip.BottomRightRadius = new Vector2((float)corners.BottomRight);
        visual.Clip = clip;
        art.SizeChanged += (_, args) =>
        {
            clip.Right = (float)args.NewSize.Width;
            clip.Bottom = (float)args.NewSize.Height;
        };
    }
}
