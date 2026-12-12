using System.Diagnostics;
using Mambo.App.Images;
using Mambo.App.Shell;
using Mambo.App.ViewModels;
using Mambo.App.Views;
using Mambo.App.Views.Controls;
using Mambo.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Mambo.App.Debug;

internal static partial class UiLabSmoke
{
    private static async Task RunHomeScrollOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new UiLabReport { Stage = "首页首屏", AnimationsEnabled = Themes.Motion.AnimationsEnabled };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        token = deadline.Token;
        try
        {
            await WaitForHomeImagesAsync(window, token);
            var home = window.Shell.PageHost.PresentedPage.As<HomePage>();
            var scroller = home.FindName("Scroller").As<ScrollView>();
            var rails = home.FindName("RailList").As<ItemsRepeater>();
            var models = (IReadOnlyList<RailViewModel>)rails.ItemsSource;
            int LoadedRows() => models.Count(row => row.HasItems);
            await WaitAsync(() => models.Count > 1 && LoadedRows() > 1 && scroller.ScrollableHeight > 0, token);
            report.HomeRailCount = models.Count;
            report.HomeRailsLoadedAtStart = LoadedRows();
            report.Stage = "首页连续滚轮下滚";
            var rate = ProbeDisplay.GetRefreshRate(WinRT.Interop.WindowNative.GetWindowHandle(window));
            using var process = Process.GetCurrentProcess();
            var measurement = await UiPerformanceProbe.MeasureWindowAsync("HomeWheel", 0, scroller.ScrollableHeight,
                scroller, rails, process, ImageLoader.Current, rate, true, token, home.Wheel);
            report.HomeScroll = measurement;
            if (!measurement.FrameTimingSupported || measurement.MovingSamples < 10 || report.HomeRailsLoadedAtStart == models.Count)
                throw new InvalidOperationException("首页没有按视口加载或滚动样本不足。");
            report.Stage = "首页末行";
            await WaitAsync(() => scroller.State == ScrollingInteractionState.Idle &&
                rails.TryGetElement(models.Count - 1) is CardRail { Rail.Items.Count: 16 }, token);
            await WaitForHomeImagesAsync(window, token);
            report.HomeRailsLoadedAtEnd = LoadedRows();
            await ShotAsync(window, Path.GetDirectoryName(Path.GetFullPath(reportPath))!, "home-bottom", report, token);
            report.Stage = "首页反向滚动";
            var bottom = scroller.VerticalOffset;
            if (!home.Wheel.TryScroll(120)) throw new InvalidOperationException("滚轮没有接管反向输入。");
            await WaitAsync(() => scroller.VerticalOffset < bottom - 90, token);
            report.Stage = "首页返回顶部";
            home.Wheel.Stop();
            scroller.JumpTo(0);
            await WaitAsync(() => scroller.VerticalOffset < 1 && scroller.State == ScrollingInteractionState.Idle, token);
            report.Stage = "首页首行复用";
            await WaitAsync(() => rails.TryGetElement(1) is CardRail { Rail.Items.Count: 16 }, token);

            report.Stage = "首页惯性中反向";
            if (!home.Wheel.TryScroll(-360)) throw new InvalidOperationException("滚轮未启动。");
            await WaitAsync(() => scroller.VerticalOffset > 120 && scroller.State == ScrollingInteractionState.Animation, token);
            var turningPoint = scroller.VerticalOffset;
            report.Stage = "首页惯性反向停稳";
            if (!home.Wheel.TryScroll(120)) throw new InvalidOperationException("反向滚轮未接管。");
            await WaitAsync(() => scroller.VerticalOffset < turningPoint - 75 && scroller.State == ScrollingInteractionState.Idle, token);
            report.Stage = "首页连续输入和多段反向";
            var start = scroller.VerticalOffset;
            if (!home.Wheel.TryScroll(-120) || !home.Wheel.TryScroll(-120))
                throw new InvalidOperationException("未接管相邻滚轮刻度。");
            await WaitAsync(() => scroller.VerticalOffset > start + 150 && scroller.State == ScrollingInteractionState.Idle, token);
            if (scroller.VerticalOffset > start + 320) throw new InvalidOperationException("重复消费了滚轮刻度。");
            for (var i = 0; i < 4; i++)
            {
                var before = scroller.VerticalOffset;
                if (!home.Wheel.TryScroll(-120)) throw new InvalidOperationException("未接管连续滚轮。");
                await WaitAsync(() => scroller.VerticalOffset > before + 12, token);
            }
            turningPoint = scroller.VerticalOffset;
            if (!home.Wheel.TryScroll(120)) throw new InvalidOperationException("连续滚动无法反向。");
            await WaitAsync(() => scroller.VerticalOffset < turningPoint - 75 && scroller.State == ScrollingInteractionState.Idle, token);
            if (Program.Arguments.Contains("--wheel-input", StringComparer.Ordinal))
                await CheckWheelInputAsync(window, scroller, report, token);
            report.Home = report.Passed = true;
            report.Stage = "完成";
        }
        catch (Exception error)
        {
            report.FailureStage = report.Stage;
            report.ErrorKind = error.GetType().Name;
            report.HResult = $"0x{error.HResult:X8}";
        }
        finally
        {
            report.CompletedAtUtc = DateTimeOffset.UtcNow;
            await SaveReportAsync(report, reportPath);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }

    private static async Task CheckWheelInputAsync(MainWindow window, ScrollView scroller, UiLabReport report, CancellationToken token)
    {
        report.Stage = "海报上方的 Windows 单格滚轮";
        using var input = new UiInputProbe(window);
        await input.AcquireAsync(token);
        scroller.JumpTo(1200);
        await WaitAsync(() => Math.Abs(scroller.VerticalOffset - 1200) < 1 && scroller.State == ScrollingInteractionState.Idle, token);
        await input.MoveAsync(scroller, new(scroller.ActualWidth / 2, scroller.ActualHeight / 2), token);
        var start = scroller.VerticalOffset;
        input.Wheel(-120, token);
        await WaitAsync(() => scroller.VerticalOffset > start && scroller.State == ScrollingInteractionState.Idle, token);
        report.WheelSingleDistance = scroller.VerticalOffset - start;
        if (report.WheelSingleDistance is < 100 or > 160) throw new InvalidOperationException("滚轮单格未正常微调。");

        report.Stage = "Windows 滚轮快速连拨";
        start = scroller.VerticalOffset;
        for (var i = 0; i < 8; i++)
        {
            if (i > 0) await Task.Delay(12, token);
            input.Wheel(-120, token);
        }
        await Task.Delay(100, token);
        report.WheelBurstEarlyDistance = scroller.VerticalOffset - start;
        await WaitAsync(() => scroller.State == ScrollingInteractionState.Idle, token);
        report.WheelBurstDistance = scroller.VerticalOffset - start;
        if (report.WheelBurstEarlyDistance < report.WheelBurstDistance * 0.75 ||
            report.WheelBurstDistance < report.WheelSingleDistance * 10)
            throw new InvalidOperationException("快速连拨丢失刻度、没有加速或余程过长。");

        report.Stage = "Windows 细分滚轮";
        start = scroller.VerticalOffset;
        input.Wheel(30, token);
        await WaitAsync(() => scroller.VerticalOffset < start && scroller.State == ScrollingInteractionState.Idle, token);
        if (Math.Abs(start - scroller.VerticalOffset - report.WheelSingleDistance / 4) > 2)
            throw new InvalidOperationException("细分滚轮没有按比例移动。");
    }

    private static async Task RunPerfProbeOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new UiLabReport { Stage = "PerfProbe", AnimationsEnabled = Themes.Motion.AnimationsEnabled };
        var services = window.Services;
        var navigation = services.GetRequiredService<Navigator>();
        var library = services.GetRequiredService<ILibraryService>();
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            using var libraries = library.ObserveLibraries(token);
            await libraries.RefreshAsync(token);
            await WaitAsync(() => libraries.IsInitialized && libraries.Current.Length > 0, token);
            var movies = libraries.Current.First(item => item.Kind == LibraryKind.Movies);
            var fromStartup = Program.Arguments.Contains("--perf-from-startup", StringComparer.Ordinal);
            if (!fromStartup) await WaitForHomeImagesAsync(window, token);
            var refreshRate = ProbeDisplay.GetRefreshRate(WinRT.Interop.WindowNative.GetWindowHandle(window));
            var navigationStart = Stopwatch.GetTimestamp();
            navigation.Navigate(Route.Library(movies.Id));
            // 侧栏直达会先设置转场目标，快速返回的首批数据也可能早于第一次布局。计时仍从导航前开始。
            await WaitAsync(() => window.Shell.PageHost.PresentedPage is LibraryPage
                { IsLoaded: true, XamlRoot: not null, ActualWidth: > 0, ActualHeight: > 0, ViewModel.Cards.IsInitialized: true }, token);
            var moviePage = window.Shell.PageHost.PresentedPage.As<LibraryPage>();
            report.Library = moviePage.ViewModel.Cards.Items.Count > 0;
            report.Performance = await UiPerformanceProbe.RunAsync(moviePage, token, navigationStart, refreshRate);
            report.Performance.NavigationOrigin = fromStartup ? "Startup" : "LoadedHome";
            if (report.Performance.Status == "Measured" && Program.Arguments.Contains("--perf-wheel", StringComparer.Ordinal))
            {
                // 与五个定距对比窗口分开，用真实滚轮路径穿过尚未展示的网格行。
                report.Stage = "资料库连续滚轮";
                var scroller = moviePage.FindName("Scroller").As<ScrollView>();
                var grid = moviePage.FindName("Grid").As<ItemsRepeater>();
                var start = Math.Max(0, scroller.ScrollableHeight - 10 * scroller.ViewportHeight);
                scroller.JumpTo(start);
                await WaitAsync(() => Math.Abs(scroller.VerticalOffset - start) <= 1 && scroller.State == ScrollingInteractionState.Idle, token);
                using var process = Process.GetCurrentProcess();
                report.LibraryWheel = await UiPerformanceProbe.MeasureWindowAsync("LibraryWheel", start, scroller.ScrollableHeight,
                    scroller, grid, process, ImageLoader.Current, refreshRate, true, token, moviePage.Wheel);
                if (!report.LibraryWheel.FrameTimingSupported || report.LibraryWheel.MovingSamples < 10)
                    throw new InvalidOperationException("资料库滚轮采样未覆盖目标区间。");
                await WaitAsync(() => scroller.State == ScrollingInteractionState.Idle, token);
            }
            report.Stage = "PagedCards";
            PagedCardProbe.VerifyUpdates();
            report.Passed = report.Performance.Status == "Measured" && report.Performance.AllItemsLoaded;
            report.Stage = "完成";
        }
        catch (Exception error)
        {
            report.FailureStage = report.Stage;
            report.ErrorKind = error.GetType().Name;
            report.HResult = $"0x{error.HResult:X8}";
        }
        finally
        {
            report.CompletedAtUtc = DateTimeOffset.UtcNow;
            await SaveReportAsync(report, reportPath);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }

    private static async Task WaitForHomeImagesAsync(MainWindow window, CancellationToken token)
    {
        await WaitAsync(() => window.Shell.PageHost.PresentedPage is HomePage { HasFirstContent: true }, token);
        var home = (HomePage)window.Shell.PageHost.PresentedPage!;
        await home.PendingPresentation.WaitAsync(token);
        var loader = ImageLoader.Current ?? throw new InvalidOperationException("缺少图片加载器。");
        var quietSince = Stopwatch.GetTimestamp();
        var calls = loader.FetchStartedCount;
        while (Stopwatch.GetElapsedTime(quietSince).TotalMilliseconds < 150)
        {
            await Task.Delay(25, token);
            if (loader.HasPendingDecodes || loader.ActiveFetchCount > 0 || calls != loader.FetchStartedCount)
            {
                quietSince = Stopwatch.GetTimestamp();
                calls = loader.FetchStartedCount;
            }
        }
    }

    private static async Task RunNavigationSmokeOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new UiLabReport { Stage = "NavigationSmoke" };
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            report.AnimationsEnabled = Themes.Motion.AnimationsEnabled;
            report.Navigation = await NavigationSmoke.RunAsync(window, token);
            report.Passed = report.Navigation.Passed;
            report.Stage = report.Passed ? "完成" : report.Navigation.Stage;
        }
        catch (Exception error)
        {
            report.FailureStage = report.Stage;
            report.ErrorKind = error.GetType().Name;
            report.HResult = $"0x{error.HResult:X8}";
        }
        finally
        {
            report.CompletedAtUtc = DateTimeOffset.UtcNow;
            await SaveReportAsync(report, reportPath);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }
}
