using System.Collections.Immutable;
using Mambo.App.Shell;
using Mambo.App.ViewModels;
using Mambo.App.Views;
using Mambo.App.Views.Controls;
using Mambo.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinRT;

namespace Mambo.App.Debug;

internal static partial class UiLabSmoke
{
    // 扣住首屏响应，先量两种列数的真实布局，再放行数据，在相同宽度比较图片与文字槽。
    private static async Task CheckGridSkeletonsAsync(MainWindow window, MotionReport report, CancellationToken token)
    {
        var services = window.Services;
        var library = services.GetRequiredService<ILibraryService>();
        using var libraries = library.ObserveLibraries(token);
        await libraries.RefreshAsync(token);
        var movies = libraries.Current.First(item => item.Kind == LibraryKind.Movies);
        var scheduler = services.GetRequiredService<IUiScheduler>();
        using var recentRead = new MotionPagedQuery<MediaItem>(scheduler, token);
        var searchReads = new Dictionary<string, MotionPagedQuery<MediaItem>>(StringComparer.Ordinal);
        using var fixture = new MotionLibraryFixture(library, scheduler)
        {
            RecentOverride = recentRead,
            SearchOverride = (id, scope) => searchReads[id] = new(scheduler, scope),
        };
        fixture.HoldLibrary(movies.Id);
        var items = Enumerable.Range(1, 18).Select(i => new MediaItem($"grid-{i}", $"影片 {i}", MediaKind.Movie)).ToImmutableArray();
        var well = window.Shell.FindName("WellContent").As<Grid>();
        using var posters = new LibraryPage(new LibraryViewModel(fixture, services.GetRequiredService<ILibraryPreferences>(), movies),
            services.GetRequiredService<WindowContext>());
        await CompareAsync("Library", posters, () => fixture.LibraryRequests[^1].Query.Complete(items));
        using var recent = new RecentPage(new RecentViewModel(fixture));
        await CompareAsync("Recent", recent, () => recentRead.Complete(items));
        using var search = new SearchPage(new SearchViewModel(fixture, "影片"));
        await CompareAsync("Search", search, () => searchReads[search.ViewModel.Groups[0].LibraryId].Complete(items));
        MotionCheck(report, "SearchPendingGroupsDoNotReplaceReadyResults", search.ViewModel.Groups.Any(g => g.Cards.IsLoadingFirst && g.IsVisible) &&
            search.ViewModel.Groups.Any(g => g.IsVisible && g.Cards.Items.Count == items.Length));

        async Task CompareAsync(string name, FrameworkElement page, Action deliver)
        {
            report.Stage = name + "LoadingGrid";
            page.HorizontalAlignment = HorizontalAlignment.Left;
            page.Width = 712;
            well.Children.Add(page);
            try
            {
                CardSkeletonGrid? skeleton = null;
                var groups = page.FindName("GroupRepeater") as ItemsRepeater;
                await MotionUntilAsync(() => (groups is null ? page : groups.TryGetElement(0)) is FrameworkElement root &&
                    (skeleton = MotionDescendants<CardSkeletonGrid>(root).FirstOrDefault(grid =>
                        grid.TryGetElement(0) is FrameworkElement { ActualWidth: > 0 })) is not null, token);
                var source = skeleton!;
                var results = VisualTreeHelper.GetParent(source).As<Panel>().Children.OfType<ItemsRepeater>().Single(r => r != source);
                double[] widths = [712, 892];
                var samples = new List<(Rect Art, Rect Copy)[]>();
                foreach (var width in widths)
                {
                    await ResizeAsync(width);
                    samples.Add(Enumerable.Range(0, source.ItemsSourceView.Count).Select(index =>
                    {
                        var card = source.TryGetElement(index).As<CardSkeleton>();
                        return (Bounds(card.Children[0].As<FrameworkElement>()), Bounds(card.Children[1].As<FrameworkElement>()));
                    }).ToArray());
                }
                MotionCheck(report, name + "SkeletonRefitsColumns", samples[1].Length > samples[0].Length);
                report.Stage = name + "DeliverFirstPage";
                deliver();
                await MotionUntilAsync(() => source.Visibility == Visibility.Collapsed && results.TryGetElement(0) is FrameworkElement { ActualWidth: > 0 }, token);
                for (var i = widths.Length - 1; i >= 0; i--)
                {
                    await ResizeAsync(widths[i]);
                    var sample = samples[i];
                    report.Stage = $"{name}{widths[i]}RealGrid";
                    await MotionUntilAsync(() => results.TryGetElement(sample.Length) is FrameworkElement { ActualWidth: > 0 }, token);
                    var error = 0d;
                    for (var j = 0; j < sample.Length; j++)
                    {
                        var card = results.TryGetElement(j).As<FrameworkElement>();
                        error = Math.Max(error, Delta(sample[j].Art, Bounds(card.FindName("Art").As<FrameworkElement>())));
                        error = Math.Max(error, Delta(sample[j].Copy, Bounds(card.FindName("Copy").As<FrameworkElement>())));
                    }
                    var nextRow = Bounds(results.TryGetElement(sample.Length).As<FrameworkElement>());
                    var tolerance = 1 / page.XamlRoot.RasterizationScale + 0.01;
                    report.Measurements[$"{name}{widths[i]}MaxDeltaDip"] = error;
                    MotionCheck(report, $"{name}{widths[i]}SlotsAlign", error <= tolerance && Math.Abs(nextRow.Left - sample[0].Art.Left) <= tolerance &&
                        nextRow.Top > sample[^1].Copy.Top);
                }
            }
            finally { well.Children.Remove(page); }

            async Task ResizeAsync(double width)
            {
                page.Width = width;
                await MotionUntilAsync(() => Math.Abs(page.ActualWidth - width) < 1, token);
                await AwaitNextRenderingAsync(token);
            }
            Rect Bounds(FrameworkElement element) => element.TransformToVisual(page).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }
        static double Delta(Rect a, Rect b) => Math.Max(Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)),
            Math.Max(Math.Abs(a.Width - b.Width), Math.Abs(a.Height - b.Height)));
    }
}
