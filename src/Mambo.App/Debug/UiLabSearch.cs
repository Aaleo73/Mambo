using System.Text.Json;
using Mambo.App.Shell;
using Mambo.App.Views;
using Mambo.App.Views.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Mambo.App.Debug;

internal static partial class UiLabSmoke
{
    private static async Task<SearchPage> SubmitSidebarSearchAsync(MainWindow window, string text, CancellationToken token)
    {
        var sidebar = window.Shell.Sidebar;
        var box = sidebar.FindName("SearchBox").As<TextBox>();
        await MotionUntilAsync(() => box.IsLoaded && box.IsEnabled, token);
        box.Text = text;
        InvokeMotionButton(MotionDescendants<Button>(sidebar).Single(button => AutomationProperties.GetName(button) == "开始搜索"));
        await MotionUntilAsync(() => window.Shell.PageHost.CurrentPage is SearchPage page &&
            page.ViewModel.QueryTag == $"“{text}”" && page.ViewModel.Cards.IsInitialized, token);
        await window.Shell.PageHost.PendingTransition.WaitAsync(token);
        return window.Shell.PageHost.CurrentPage.As<SearchPage>();
    }

    private static async Task CheckChineseTitleAsync(MainWindow window, MotionReport report, CancellationToken token)
    {
        var page = await SubmitSidebarSearchAsync(window, "星　际，回声", token);
        var results = page.FindName("Results").As<ItemsRepeater>();
        await MotionUntilAsync(() => results.TryGetElement(0) is LandscapeCard { ActualWidth: > 0 }, token);
        MotionCheck(report, "ChineseSearchShowsOneSeriesCard", results.ItemsSourceView.Count == 1 &&
            results.TryGetElement(0) is LandscapeCard { Item.Title: "星际回声", Item.Id: "demo-series-001" });
    }

    private static async Task RunSearchOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new MotionReport();
        var path = string.IsNullOrWhiteSpace(reportPath)
            ? Path.Combine(Path.GetTempPath(), "Mambo", "search-smoke", Guid.NewGuid().ToString("N"), "report.json")
            : Path.GetFullPath(reportPath);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            report.Stage = "SubmitChineseTitle";
            await CheckChineseTitleAsync(window, report, token);
            await ShotAsync(window, directory, "search-title", new UiLabReport(), token);

            report.Stage = "ScrollSearchResults";
            var page = await SubmitSidebarSearchAsync(window, "电，影 ０", token);
            var cards = page.ViewModel.Cards;
            var scroller = page.FindName("Scroller").As<ScrollView>();
            await MotionUntilAsync(() => !cards.IsLoadingMore && scroller.ScrollableHeight > 0, token);
            var firstIds = cards.Items.Select(card => card.Id).ToArray();
            MotionCheck(report, "SearchHasNoManualPaging", cards.HasMore &&
                !MotionDescendants<Button>(page).Any(button => button.Content is "加载更多"));
            scroller.JumpTo(scroller.ScrollableHeight);
            await MotionUntilAsync(() => cards.Items.Count > firstIds.Length, token);
            var ids = cards.Items.Select(card => card.Id).ToArray();
            MotionCheck(report, "SearchAppendsDistinctIds", firstIds.SequenceEqual(ids.Take(firstIds.Length)) &&
                ids.Distinct(StringComparer.Ordinal).Count() == ids.Length);
            await AwaitNextRenderingAsync(token);
            scroller.JumpTo(scroller.ScrollableHeight);
            var results = page.FindName("Results").As<ItemsRepeater>();
            await MotionUntilAsync(() => results.TryGetElement(ids.Length - 1) is LandscapeCard { ActualWidth: > 0 }, token);
            MotionCheck(report, "AppendedCardRendered", results.TryGetElement(ids.Length - 1) is LandscapeCard card && card.Item?.Id == ids[^1]);
            await ShotAsync(window, directory, "search-scroll", new UiLabReport(), token);

            report.Stage = "EmptySearch";
            page = await SubmitSidebarSearchAsync(window, "不存在的合成片名", token);
            MotionCheck(report, "EmptySearchShowsState", page.ViewModel.Cards.Items.Count == 0 &&
                MotionDescendants<StateView>(page).Any(view => view.Visibility == Visibility.Visible && view.Title == page.ViewModel.NoResultsTitle));
            report.Passed = true;
            report.Stage = "Completed";
        }
        catch (Exception error) { report.FailureKind = error.GetType().Name; }
        finally
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, UiLabJsonContext.Default.MotionReport), CancellationToken.None);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }
}
