using System.Diagnostics;
using Mambo.App.Images;
using Mambo.App.Shell;
using Mambo.App.Views;
using Mambo.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Mambo.App.Debug;

internal static partial class UiLabSmoke
{
    private static async Task RunPerfProbeOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new UiLabReport { Stage = "PerfProbe" };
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
            await WaitAsync(() => window.Shell.PageHost.PresentedPage is LibraryPage page && page.ViewModel.Cards.IsInitialized, token);
            var moviePage = (LibraryPage)window.Shell.PageHost.CurrentPage!;
            report.Library = moviePage.ViewModel.Cards.Items.Count > 0;
            report.Performance = await UiPerformanceProbe.RunAsync(moviePage, token, navigationStart, refreshRate);
            report.Performance.NavigationOrigin = fromStartup ? "Startup" : "LoadedHome";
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
