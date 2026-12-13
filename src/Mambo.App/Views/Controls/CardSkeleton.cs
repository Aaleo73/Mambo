using Mambo.App.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Mambo.App.Views.Controls;

/// <summary>与对应卡片使用相同的图高、文字槽和行距；自适应网格在测量首项时即可取得正确行高。</summary>
internal sealed partial class CardSkeleton : StackPanel
{
    private readonly CardArtSize size;
    private readonly Border art;
    private readonly Border title;
    private readonly Border subtitle;
    private double measuredWidth = double.NaN;

    private CardSkeleton(bool landscape, bool adaptive = false, bool episode = false)
    {
        size = landscape ? CardArtSize.Wide : CardArtSize.Poster;
        if (!adaptive) Width = size.Width;
        IsHitTestVisible = false;
        var resources = Application.Current.Resources;
        var style = XamlResources.Style(resources, "SkeletonBlockStyle");
        art = new Border
        {
            Style = XamlResources.Style(resources, "SkeletonArtBorderStyle"),
            CornerRadius = (CornerRadius)resources[landscape ? "LandscapeCornerRadius" : "PosterCornerRadius"],
        };
        Children.Add(art);
        var copy = new StackPanel
        {
            Margin = (Thickness)resources[episode ? "EpisodeCopyMargin" : "CardCopyMargin"],
            Height = (double)resources[landscape ? "LandscapeCopyHeight" : "PosterCopyHeight"],
            Spacing = (double)resources[episode ? "EpisodeCopySpacing" : "CardCopySpacing"],
        };
        var lineHeight = (double)resources["CardLineHeight"];
        title = Line(copy, style, lineHeight, 14);
        subtitle = Line(copy, style, lineHeight, 12);
        Children.Add(copy);
    }

    private static Border Line(StackPanel copy, Style style, double lineHeight, double inkHeight)
    {
        var bar = new Border { Style = style, Height = inkHeight, CornerRadius = new CornerRadius(inkHeight / 2),
            Margin = new Thickness(0, (lineHeight - inkHeight) / 2, 0, (lineHeight - inkHeight) / 2), HorizontalAlignment = HorizontalAlignment.Left };
        copy.Children.Add(bar);
        return bar;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) && availableSize.Width > 0 ? availableSize.Width : size.Width;
        if (width != measuredWidth)
        {
            measuredWidth = width;
            art.Height = size.HeightAt(width);
            title.Width = Math.Round(width * 0.70);
            subtitle.Width = Math.Round(width * 0.45);
        }
        return base.MeasureOverride(availableSize);
    }

    public static FrameworkElement Create(bool landscape) => new CardSkeleton(landscape);
    public static FrameworkElement CreateAdaptive(bool landscape) => new CardSkeleton(landscape, adaptive: true);
    public static FrameworkElement CreateEpisode() => new CardSkeleton(true, episode: true);

    public static FrameworkElement CreatePerson()
    {
        var resources = Application.Current.Resources;
        var style = XamlResources.Style(resources, "SkeletonBlockStyle");
        var width = (double)resources["PersonCardWidth"];
        var card = new StackPanel { Width = width, IsHitTestVisible = false };
        card.Children.Add(new Border
        {
            Style = XamlResources.Style(resources, "SkeletonArtBorderStyle"),
            Height = 176,
            Margin = new Thickness(0, 0, 0, 9),
            CornerRadius = (CornerRadius)resources["PersonCornerRadius"],
        });
        card.Children.Add(new Border
        {
            Style = style,
            Width = 76,
            Height = 13,
            CornerRadius = new CornerRadius(6.5),
            Margin = new Thickness(0, 3, 0, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        card.Children.Add(new Border
        {
            Style = style,
            Width = 52,
            Height = 11,
            CornerRadius = new CornerRadius(5.5),
            Margin = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        return card;
    }

    public static void FitRail(StackPanel row, double viewportWidth, bool landscape, bool episode = false)
    {
        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0) return;
        var pitch = (landscape ? CardArtSize.Wide : CardArtSize.Poster).Width + row.Spacing;
        var count = (int)Math.Ceiling(Math.Max(0, viewportWidth - row.Padding.Left) / pitch);
        while (row.Children.Count > count) row.Children.RemoveAt(row.Children.Count - 1);
        while (row.Children.Count < count) row.Children.Add(episode ? CreateEpisode() : Create(landscape));
    }

    public static void FitPeopleRail(StackPanel row, double viewportWidth)
    {
        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0) return;
        var pitch = (double)Application.Current.Resources["PersonCardWidth"] + row.Spacing;
        var count = (int)Math.Ceiling(Math.Max(0, viewportWidth - row.Padding.Left) / pitch);
        while (row.Children.Count > count) row.Children.RemoveAt(row.Children.Count - 1);
        while (row.Children.Count < count) row.Children.Add(CreatePerson());
    }
}
