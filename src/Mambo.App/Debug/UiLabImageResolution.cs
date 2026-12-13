using System.Buffers.Binary;
using System.Runtime.InteropServices.WindowsRuntime;
using Mambo.App.Images;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Mambo.App.Views;
using Mambo.App.Views.Controls;
using Mambo.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinRT;

namespace Mambo.App.Debug;

internal static partial class UiLabSmoke
{
    private static async Task RunImageResolutionOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new MotionReport();
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            await CheckHeroDetailResolutionAsync(window, report, token);
            await RunImageResolutionAsync(window, report, token, comparePosterWidths: true);
            report.Passed = true;
            report.Stage = "Completed";
        }
        catch (Exception error) { report.FailureKind = error.GetType().Name; }
        finally
        {
            var path = Path.GetFullPath(reportPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(report, UiLabJsonContext.Default.MotionReport), CancellationToken.None);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }

    private static async Task CheckHeroDetailResolutionAsync(MainWindow window, MotionReport report, CancellationToken token)
    {
        report.Stage = "首页轮播首次进入详情";
        var host = window.Shell.PageHost;
        var backdrop = window.Shell.FindName("HeroBackdrop").As<HeroBackdropPresenter>();
        await MotionUntilAsync(() => host.CurrentPage is HomePage { Carousel.Count: >= 2 } && backdrop.DisplayedSurface is not null, token);
        var hero = host.CurrentPage.As<HomePage>().Carousel;
        await SettleHeroAsync(hero, backdrop, token);

        // 模拟分数 DPI 下 ScrollView 内的轮播略窄于背景。固定在 960 DIP 解码下限以上，
        // 再换一张图，避免复用上一张已解码的大图掩盖尺寸差异。
        var well = backdrop.Parent.As<Grid>();
        var originalWidth = well.Width;
        var originalMaxWidth = hero.MaxWidth;
        try
        {
            well.Width = 1200;
            hero.MaxWidth = 1198;
            await AwaitNextRenderingAsync(token);
            await SelectHeroAsync(hero, 1, token);
            await SettleHeroAsync(hero, backdrop, token);
            MotionCheck(report, "HeroForegroundNarrowerThanBackdrop", HeroCueMatches(hero, 1) &&
                hero.ActualWidth > 960 && hero.ActualWidth < backdrop.ActualWidth);
            var surface = backdrop.DisplayedSurface;
            var expectedWidth = ImageLoader.GetPixelWidth(backdrop.ActualWidth, backdrop.XamlRoot.RasterizationScale);
            var fetches = backdrop.FetchStartedCount;
            var decodes = backdrop.DecodeStartedCount;
            bool SameBackdrop() => surface is not null && backdrop.DisplayedDecodeWidth == expectedWidth &&
                ReferenceEquals(surface, backdrop.DisplayedSurface) && backdrop.FetchStartedCount == fetches &&
                backdrop.DecodeStartedCount == decodes;
            report.Measurements["HeroDecodeWidth"] = backdrop.DisplayedDecodeWidth;
            InvokeMotionButton(hero.FindName("Root").As<Button>());
            await MotionUntilAsync(() => host.CurrentPage is DetailPage { ViewModel.HasContent: true }, token);
            await host.PendingTransition.WaitAsync(token);
            await backdrop.PendingTransition.WaitAsync(token);
            report.Measurements["HeroDetailDecodeWidth"] = backdrop.DisplayedDecodeWidth;
            MotionCheck(report, "HeroDetailKeepsSurfaceAcrossLayoutRounding", SameBackdrop());

            window.Services.GetRequiredService<Navigator>().GoBack();
            await host.PendingTransition.WaitAsync(token);
            await SettleHeroAsync(hero, backdrop, token);
            MotionCheck(report, "HeroReturnKeepsSurfaceAcrossLayoutRounding",
                host.PresentedPage is HomePage && HeroCueMatches(hero, 1) && SameBackdrop());
        }
        finally
        {
            hero.MaxWidth = originalMaxWidth;
            well.Width = originalWidth;
        }
    }

    private static async Task RunImageResolutionAsync(MainWindow window, MotionReport report, CancellationToken token, bool comparePosterWidths = false)
    {
        report.Stage = "ImageResolution";
        var services = window.Services;
        services.GetRequiredService<Navigator>().Navigate(Route.Settings);
        await window.Shell.PageHost.PendingTransition.WaitAsync(token);
        var library = services.GetRequiredService<ILibraryService>();
        using var libraries = library.ObserveLibraries(token);
        await libraries.RefreshAsync(token);
        using var items = library.ObserveLibrary(libraries.Current.First(item => item.Kind == LibraryKind.Movies).Id, new(), scopeToken: token);
        await items.RefreshAsync(token);
        using var images = new MotionImageScope(new FullSizeDiagnosticImages(services.GetRequiredService<IImageService>()));
        var image = new ImageRef(items.Items[0].Id, ImageKind.Primary, "image-resolution-scale");
        var normal = await images.Loader.LoadAsync(image, 150, 1, ImagePriority.Visible, token);
        var medium = await images.Loader.LoadAsync(image, 150, 1.5, ImagePriority.Visible, token);
        var high = await images.Loader.LoadAsync(image, 150, 2, ImagePriority.Visible, token);
        report.Measurements["ImageDecodePixelsAt100Percent"] = normal?.DecodePixelWidth ?? 0;
        report.Measurements["ImageDecodePixelsAt150Percent"] = medium?.DecodePixelWidth ?? 0;
        report.Measurements["ImageDecodePixelsAt200Percent"] = high?.DecodePixelWidth ?? 0;
        MotionCheck(report, "ImageCacheSeparatesPhysicalResolutions", normal is not null && medium is not null && high is not null &&
            !ReferenceEquals(normal, medium) && !ReferenceEquals(medium, high));
        MotionCheck(report, "ImageDecodingMatchesPhysicalPixels", normal!.DecodePixelWidth == 150 && medium!.DecodePixelWidth == 225 && high!.DecodePixelWidth == 300 &&
            normal.DecodePixelType == DecodePixelType.Physical && medium.DecodePixelType == DecodePixelType.Physical && high.DecodePixelType == DecodePixelType.Physical);
        var equivalent = await images.Loader.LoadAsync(image, 200, 1.5, ImagePriority.Visible, token);
        MotionCheck(report, "EquivalentPhysicalResolutionReusesImage", ReferenceEquals(high, equivalent));
        MotionCheck(report, "AdaptivePosterBurstBudgetIsBounded",
            ImageLoader.CardStartBudget(21, 0, true) == 6 && ImageLoader.CardStartBudget(15, 6, true) == 6 &&
            ImageLoader.CardStartBudget(21, 7, true) == 4 && ImageLoader.CardStartBudget(7, 0, true) == 4 &&
            ImageLoader.CardStartBudget(21, 0, false) == 4);

        var pattern = image with { Tag = "image-resolution-stripes" };
        var lowPattern = await images.Loader.LoadAsync(pattern, 150, 1, ImagePriority.Visible, token);
        var highPattern = await images.Loader.LoadAsync(pattern, 150, 2, ImagePriority.Visible, token);
        var well = window.Shell.FindName("WellContent").As<Grid>();
        var lowContrast = await MeasureImageContrastAsync(well, lowPattern!, token);
        var highContrast = await MeasureImageContrastAsync(well, highPattern!, token);
        report.Measurements["UpscaledImageContrast"] = lowContrast;
        report.Measurements["PhysicalSizeImageContrast"] = highContrast;
        MotionCheck(report, "PhysicalResolutionPreservesRenderedDetail", highContrast > lowContrast * 1.2);

        var adaptiveImage = image with { Tag = "image-resolution-adaptive" };
        var replacementImage = new ImageRef(items.Items[1].Id, ImageKind.Primary, "image-resolution-replacement");
        var poster = new PosterCard
        {
            IsAdaptive = true,
            Width = 150,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Item = new MediaCardViewModel(items.Items[0] with { Images = [adaptiveImage] }, CardContext.Library, false),
        };
        var mount = new Grid { IsHitTestVisible = false };
        mount.Children.Add(poster);
        Motion.SetEntranceSuppressed(mount, true);
        well.Children.Add(mount);
        try
        {
            var picture = poster.FindName("Picture").As<RemoteImage>();
            await MotionUntilAsync(() => picture.CurrentImage is not null && !picture.IsLoading, token);
            var original = picture.CurrentImage;
            var displayPixels = Math.Ceiling(picture.ActualWidth * picture.XamlRoot.RasterizationScale);
            var posterPixels = original.As<BitmapImage>().DecodePixelWidth;
            MotionCheck(report, "AdaptivePosterRoundsUpAfterScaling", posterPixels % 8 == 0 &&
                posterPixels >= displayPixels && posterPixels < displayPixels + 8 &&
                ReferenceEquals(original, images.Loader.TryGetDecoded(adaptiveImage, posterPixels)));
            var pending = 0;
            picture.Pending += (_, _) => pending++;
            images.Source.Hold(adaptiveImage);
            poster.Width = 240;
            await MotionUntilAsync(() => picture.IsLoading, token);
            MotionCheck(report, "ResizingKeepsImageAndCaptionVisible", ReferenceEquals(original, picture.CurrentImage) && pending == 0 &&
                poster.FindName("Copy").As<FrameworkElement>().Opacity == 1);
            images.Source.Release(adaptiveImage);
            await MotionUntilAsync(() => !picture.IsLoading && !ReferenceEquals(original, picture.CurrentImage), token);
            var enlarged = picture.CurrentImage.As<BitmapImage>();
            report.Measurements["AdaptiveImageDecodePixels"] = enlarged.DecodePixelWidth;
            report.Measurements["AdaptiveImageDisplayPixels"] = Math.Ceiling(picture.ActualWidth * picture.XamlRoot.RasterizationScale);
            MotionCheck(report, "AdaptiveCardUpgradesToDisplayResolution", enlarged.DecodePixelWidth >= Math.Ceiling(picture.ActualWidth * picture.XamlRoot.RasterizationScale) &&
                !picture.IsRevealing && pending == 0);

            var fetches = images.Loader.FetchStartedCount;
            poster.Width = 150;
            await AwaitNextRenderingAsync(token);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "ShrinkingCardKeepsSufficientImage", ReferenceEquals(enlarged, picture.CurrentImage) && images.Loader.FetchStartedCount == fetches);

            images.Source.Hold(adaptiveImage);
            poster.Width = 300;
            await MotionUntilAsync(() => picture.IsLoading, token);
            poster.Item = new MediaCardViewModel(items.Items[1] with { Images = [replacementImage] }, CardContext.Library, false);
            await MotionUntilAsync(() => !picture.IsLoading && picture.CurrentImage is not null && Equals(picture.Source, replacementImage), token);
            var replacement = picture.CurrentImage;
            images.Source.Release(adaptiveImage);
            await AwaitNextRenderingAsync(token);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "CancelledResolutionUpgradeCannotReplaceNewCard", ReferenceEquals(replacement, picture.CurrentImage));

            images.Source.Fail(replacementImage);
            var beforeFailedFetch = images.Loader.FetchStartedCount;
            poster.Width = 360;
            await MotionUntilAsync(() => picture.ActualWidth >= 360 && images.Loader.FetchStartedCount > beforeFailedFetch && !picture.IsLoading, token);
            MotionCheck(report, "FailedResolutionUpgradeKeepsExistingImage", ReferenceEquals(replacement, picture.CurrentImage) &&
                poster.FindName("Copy").As<FrameworkElement>().Opacity == 1);

            well.Children.Remove(mount);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "ImageResolutionUnloadReleasesBitmap", picture.CurrentImage is null && !picture.IsLoading);
        }
        finally
        {
            Motion.SetActive(mount, false);
            well.Children.Remove(mount);
        }
        if (comparePosterWidths)
        {
            report.Stage = "PosterSource";
            var bytes = await services.GetRequiredService<IImageService>().FetchAsync(image, 480, ImagePriority.Visible, token);
            await ComparePosterWidthsAsync(new PosterProbeSource(bytes), report, token);
        }
    }

    // 固定图源，隔离网络、压缩缓存和造图成本。两组各自创建空缓存，实际走 WinUI 解码。
    private sealed class PosterProbeSource(ReadOnlyMemory<byte> bytes) : IImageService
    {
        public Task<ReadOnlyMemory<byte>> FetchAsync(ImageRef image, int pixelWidth, ImagePriority priority = ImagePriority.Visible,
            CancellationToken cancellationToken = default) => Task.FromResult(bytes);
    }

    private static async Task ComparePosterWidthsAsync(IImageService source, MotionReport report, CancellationToken token)
    {
        // 六列海报在 125% 缩放下反复换绑。12 个宽度从小到大再折返，每组 144 次，未超过强引用缓存上限。
        var posters = Enumerable.Range(0, 6).Select(i => new ImageRef($"probe-{i}", ImageKind.Primary)).ToArray();
        var sizes = Enumerable.Range(159, 12).ToArray();
        var exact = await MeasureAsync("Exact", false);
        var rounded = await MeasureAsync("Rounded", true);
        MotionCheck(report, "AdaptivePosterReducesDecodesAndPixelStorage",
            rounded.Count < exact.Count && rounded.Bytes < exact.Bytes);

        async Task<(int Count, long Bytes)> MeasureAsync(string mode, bool adaptive)
        {
            using var loader = new ImageLoader(source);
            report.Stage = $"Poster{mode}Decode";
            var decoded = new HashSet<BitmapImage>(ReferenceEqualityComparer.Instance);
            var widths = new HashSet<int>();
            var maxExtra = 0;
            long allBytes = 0;
            foreach (var dip in sizes.Concat(sizes.Reverse()))
            {
                var width = ImageLoader.GetPixelWidth(dip, 1.25, adaptive);
                var required = (int)Math.Ceiling(dip * 1.25);
                if (width < required || width > required + (adaptive ? 7 : 0)) throw new InvalidOperationException();
                maxExtra = Math.Max(maxExtra, width - required);
                foreach (var image in posters)
                {
                    var bitmap = await loader.LoadPixelsAsync(image, width, ImagePriority.Visible, token);
                    if (bitmap is null || bitmap.DecodePixelWidth != width) throw new InvalidOperationException();
                    if (decoded.Count == 0)
                    {
                        report.Measurements[$"Poster{mode}FirstPixelWidth"] = bitmap.PixelWidth;
                        report.Measurements[$"Poster{mode}FirstDecodeWidth"] = bitmap.DecodePixelWidth;
                    }
                    decoded.Add(bitmap);
                    widths.Add(bitmap.DecodePixelWidth);
                    allBytes += EstimatedBytes(bitmap);
                }
            }
            var requests = posters.Length * sizes.Length * 2;
            var bytes = decoded.Sum(EstimatedBytes);
            report.Measurements[$"Poster{mode}Requests"] = requests;
            report.Measurements[$"Poster{mode}Decodes"] = decoded.Count;
            report.Measurements[$"Poster{mode}DistinctWidths"] = widths.Count;
            report.Measurements[$"Poster{mode}MaxExtraPixels"] = maxExtra;
            report.Measurements[$"Poster{mode}EstimatedBgraBytes"] = bytes;
            // 只浏览一次、没有跨尺寸复用时，取所有尺寸的平均单张开销。
            report.Measurements[$"Poster{mode}MeanImageBytes"] = (double)allBytes / requests;
            MotionCheck(report, $"Poster{mode}CacheReuse", loader.FetchStartedCount == decoded.Count &&
                decoded.Count == widths.Count * posters.Length && loader.DecodedHitCount + decoded.Count == requests);
            return (decoded.Count, bytes);
        }

        // FakeImageService 的海报是 2:3。按解码目标宽度和向上取整的高度估算 BGRA，不含对象、压缩数据和显存。
        static long EstimatedBytes(BitmapImage bitmap) => 4L * bitmap.DecodePixelWidth * ((bitmap.DecodePixelWidth * 3 + 1) / 2);
    }

    private static async Task<double> MeasureImageContrastAsync(Grid parent, BitmapImage source, CancellationToken token)
    {
        // 在相同的 300×300 物理像素区域渲染，直接读取细条纹的对比度，避免仅检查 DecodePixelWidth 属性。
        var view = new Image { Source = source, Width = 300 / parent.XamlRoot.RasterizationScale,
            Height = 300 / parent.XamlRoot.RasterizationScale, Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        parent.Children.Add(view);
        try
        {
            await AwaitNextRenderingAsync(token);
            var frame = new RenderTargetBitmap();
            await frame.RenderAsync(view, 300, 300).AsTask(token);
            var pixels = (await frame.GetPixelsAsync().AsTask(token)).ToArray();
            var values = Enumerable.Range(10, frame.PixelWidth - 20)
                .Select(x => (double)pixels[(frame.PixelHeight / 2 * frame.PixelWidth + x) * 4]).ToArray();
            var mean = values.Average();
            return Math.Sqrt(values.Average(value => (value - mean) * (value - mean)));
        }
        finally { parent.Children.Remove(view); }
    }

    // 模拟忽略 MaxWidth、始终返回大图的服务器，避免假图片尺寸恰好等于请求尺寸而掩盖解码问题。
    private sealed class FullSizeDiagnosticImages(IImageService inner) : IImageService
    {
        private readonly Lazy<byte[]> pattern = new(CreateStripePattern);
        public Task<ReadOnlyMemory<byte>> FetchAsync(ImageRef image, int pixelWidth, ImagePriority priority = ImagePriority.Visible,
            CancellationToken cancellationToken = default) => image.Tag == "image-resolution-stripes"
                ? Task.FromResult<ReadOnlyMemory<byte>>(pattern.Value) : inner.FetchAsync(image, 960, priority, cancellationToken);

        private static byte[] CreateStripePattern()
        {
            const int size = 960;
            var bytes = new byte[54 + size * size * 3];
            bytes[0] = (byte)'B';
            bytes[1] = (byte)'M';
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), size);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), size);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26), 1);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(28), 24);
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                    bytes.AsSpan(54 + (y * size + x) * 3, 3).Fill((byte)(x / 8 % 2 == 0 ? 0 : 255));
            return bytes;
        }
    }
}
