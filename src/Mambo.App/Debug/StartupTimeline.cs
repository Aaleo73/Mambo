using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Mambo.App.ViewModels;
using Mambo.App.Views;
using Mambo.App.Views.Controls;
using Mambo.Core;
using Mambo.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mambo.App.Debug;

/// <summary>从进程创建时刻量起；不记录服务器或用户数据。</summary>
internal static class StartupTimeline
{
    private static Task<StartupContinueResult>? continueNetwork;

    internal static void MeasureContinueNetwork()
    {
        // 注册早于主窗口创建。只使用首页正在观察的查询，不另建订阅、另取一份列表。
        RailViewModel.ContinueActivatedForStartup = query =>
        {
            RailViewModel.ContinueActivatedForStartup = null;
            continueNetwork = ReadContinueAsync(query);
        };
    }

    private static async Task<StartupContinueResult> ReadContinueAsync(IQuery<ImmutableArray<MediaItem>> query)
    {
        // 行的 OnUpdated 已先订阅。记录本次刷新结束后数据抵达 UI 的时刻，包含映射和行对账。
        var applied = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnUpdated(object? sender, EventArgs args)
        {
            if (!query.IsRefreshing) applied.TrySetResult(Program.UptimeMilliseconds);
        }
        query.Updated += OnUpdated;
        try
        {
            // 加入已在途的刷新。即使磁盘快照仍在有效期内，也必须等到真实读取完成。
            await query.RefreshAsync();
            if (query.Error is not null || !query.IsInitialized) return new("Failed");
            var milliseconds = await applied.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var items = query.Current;
            if (query.Error is not null || items.IsDefault) return new("Failed");
            return new(items.IsEmpty ? "Empty" : "Ready", milliseconds, items.Length);
        }
        catch (TimeoutException) { return new("TimedOut"); }
        catch (Exception) { return new("Failed"); }
        finally { query.Updated -= OnUpdated; }
    }

    internal static async Task RunProbeAsync(MainWindow window, string reportPath)
    {
        var report = new StartupReport { MilestonesMilliseconds = Program.StartupMilestones };
        try
        {
            await ObserveAsync(window, report);
            if (report.HomeContentMilliseconds == 0)
            {
                report.Status = "Unsupported";
                report.Reason = window.Shell.ViewModel.State == SessionState.LoggedOut ? "NoRestorableSession" : "HomeContentTimedOut";
            }
            else report.Status = "Measured";
        }
        catch (Exception error) { report.Status = "Failed"; report.Reason = error.GetType().Name; }

        try
        {
            await window.CloseForSmokeAsync();
        }
        catch (Exception error)
        {
            if (report.Status != "Failed") report.Reason = "Shutdown." + error.GetType().Name;
            report.Status = "Failed";
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, StartupJsonContext.Default.StartupReport));
        }
        catch (Exception error)
        {
            LifetimeProbe.Record(error);
            Environment.ExitCode = 1;
        }
        if (!window.HasCompletedShutdownForSmoke || !window.DispatcherQueue.TryEnqueue(window.Close))
        {
            Environment.ExitCode = 1;
            Application.Current.Exit();
        }
    }

    private static async Task ObserveAsync(MainWindow window, StartupReport report)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnLoaded(object sender, RoutedEventArgs args) => RecordLoaded();
        void RecordLoaded()
        {
            window.Shell.Loaded -= OnLoaded;
            // 在真实 Loaded 回调中量时，不包含稍后排队的其他 UI 工作。
            report.WindowLoadedMilliseconds = Program.UptimeMilliseconds;
            CompositionTarget.Rendering += OnRendering;
        }
        void OnClosed(object sender, WindowEventArgs args) => timeout.Cancel();
        void OnRendering(object? sender, object args)
        {
            if (timeout.IsCancellationRequested || rendered.Task.IsCompleted) return;
            if (window.Shell.ViewModel.State == SessionState.LoggedOut)
            {
                rendered.TrySetResult();
                return;
            }
            if (window.Shell.PageHost.CurrentPage is not HomePage { HasFirstContent: true, IsLoaded: true } home) return;
            try
            {
                report.HomeContentMilliseconds = Program.UptimeMilliseconds;
                var cache = window.Services.GetRequiredService<BackendRuntime>().QueryCache;
                var visible = VisibleHomeItems(home).ToArray();
                report.HomePagesCreated = window.Services.GetRequiredService<Shell.PageFactory>().HomePagesCreated;
                report.VisibleHomeCardsAtFirstContent = visible.Length;
                report.RestoredHomeCardsVisibleAtFirstContent = cache.CountRestoredHomeItems(visible);
                rendered.TrySetResult();
            }
            catch (Exception error)
            {
                rendered.TrySetException(error);
            }
        }

        try
        {
            window.Shell.Loaded += OnLoaded;
            window.Closed += OnClosed;
            if (window.Shell.IsLoaded) RecordLoaded();
            await rendered.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        finally
        {
            window.Shell.Loaded -= OnLoaded;
            window.Closed -= OnClosed;
            CompositionTarget.Rendering -= OnRendering;
        }

        // 冻结原有首屏样本后才延迟退出，两项共用同一轮 30 秒预算。
        if (continueNetwork is not null || RailViewModel.ContinueActivatedForStartup is not null)
        {
            RailViewModel.ContinueActivatedForStartup = null;
            report.SchemaVersion = 5;
            if (continueNetwork is null) report.ContinueNetwork = new("Unavailable");
            else
            {
                try { report.ContinueNetwork = await continueNetwork.WaitAsync(timeout.Token); }
                catch (OperationCanceledException) { report.ContinueNetwork = new("TimedOut"); }
            }
        }
    }

    // 排除虚拟化预取区：必须与首页及每层滚动容器的实际视口相交。
    private static IEnumerable<MediaItem> VisibleHomeItems(HomePage page)
    {
        var viewport = new Windows.Foundation.Rect(0, 0, page.ActualWidth, page.ActualHeight);
        return Visit(page, viewport);

        IEnumerable<MediaItem> Visit(DependencyObject node, Windows.Foundation.Rect clip)
        {
            if (node is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: <= 0 }) yield break;
            if (node is FrameworkElement element)
            {
                if (!element.IsLoaded) yield break;
                if (element is Microsoft.UI.Xaml.Controls.ScrollViewer or Microsoft.UI.Xaml.Controls.ScrollView or CardBase)
                {
                    var bounds = element.TransformToVisual(page).TransformBounds(
                        new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                    clip.Intersect(bounds);
                    if (clip.IsEmpty || clip.Width <= 0 || clip.Height <= 0) yield break;
                }
                if (element is CardBase { Item.Item: { } item })
                {
                    yield return item;
                    yield break;
                }
            }
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
                foreach (var item in Visit(VisualTreeHelper.GetChild(node, index), clip)) yield return item;
        }
    }
}

internal sealed class StartupReport
{
    public int SchemaVersion { get; set; } = 4;
    public string Status { get; set; } = "NotRun";
    public string Reason { get; set; } = "";
    public long WindowLoadedMilliseconds { get; set; }
    public Dictionary<string, long>? MilestonesMilliseconds { get; set; }
    public long HomeContentMilliseconds { get; set; }
    public int HomePagesCreated { get; set; }
    public int VisibleHomeCardsAtFirstContent { get; set; }
    public int RestoredHomeCardsVisibleAtFirstContent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StartupContinueResult? ContinueNetwork { get; set; }
}

internal sealed record StartupContinueResult(string Status, long Milliseconds = 0, int ItemCount = 0);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(StartupReport))]
internal sealed partial class StartupJsonContext : JsonSerializerContext;
