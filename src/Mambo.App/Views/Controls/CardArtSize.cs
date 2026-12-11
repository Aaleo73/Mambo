using Microsoft.UI.Xaml;

namespace Mambo.App.Views.Controls;

internal readonly record struct CardArtSize(double Width, double Height, bool Landscape)
{
    public static readonly CardArtSize Poster = FromResources(false);
    public static readonly CardArtSize Wide = FromResources(true);

    public double HeightAt(double width) => !double.IsFinite(width) || width <= 0 ? Height :
        Math.Round(Landscape ? width * (9d / 16) : width * Height / Width);

    private static CardArtSize FromResources(bool landscape)
    {
        var resources = Application.Current.Resources;
        return new((double)resources[landscape ? "LandscapeWidth" : "PosterWidth"],
            (double)resources[landscape ? "LandscapeHeight" : "PosterHeight"], landscape);
    }
}
