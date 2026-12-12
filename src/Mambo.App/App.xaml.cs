using Mambo.App.Composition;
using Mambo.App.Shell;
using Mambo.App.Windowing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Mambo.App;

public sealed partial class App : Application
{
    private Window? window;

    public App() => InitializeComponent();

    private static ServiceProvider BuildServices(bool fake) => new ServiceCollection()
        .AddBackendServices(fake, new UiScheduler(DispatcherQueue.GetForCurrentThread()))
        .AddUiServices()
        .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Program.MarkStartup("Launched");
#if MAMBO_DIAGNOSTICS
        var videoQualityUiSmoke = Program.Arguments.Contains(Debug.VideoQualityUiSmoke.Argument, StringComparer.Ordinal);
        var playerControlsSmoke = Program.Arguments.Contains(Debug.PlayerControlsSmoke.Argument, StringComparer.Ordinal);
        if (!videoQualityUiSmoke && !playerControlsSmoke && LabWindow.IsRequested(Program.Arguments))
        {
            window = new LabWindow();
            window.Activate();
            return;
        }
        var nativeOverlaySmoke = !videoQualityUiSmoke && !playerControlsSmoke && Program.Arguments.Contains(Debug.NativeOverlaySmoke.Argument, StringComparer.Ordinal);
        var externalHandoffSmoke = !videoQualityUiSmoke && !playerControlsSmoke && Program.Arguments.Contains(Debug.ExternalHandoffSmoke.Argument, StringComparer.Ordinal);
        var uiSmoke = Program.Arguments.Contains("--ui-smoke", StringComparer.Ordinal);
        var bulletChatSmoke = Program.Arguments.Contains(Debug.BulletChatSmoke.Argument, StringComparer.Ordinal);
        var startupSmoke = Program.Arguments.Contains("--startup-smoke", StringComparer.Ordinal);
        var fake = videoQualityUiSmoke || playerControlsSmoke || uiSmoke || bulletChatSmoke || BackendServices.IsFakeMode(Program.Arguments, Environment.GetEnvironmentVariable("MAMBO_FAKE"));
        if (startupSmoke && !fake && Program.Arguments.Contains("--startup-continue-network", StringComparer.Ordinal))
            Debug.StartupTimeline.MeasureContinueNetwork();
        if (videoQualityUiSmoke || playerControlsSmoke)
        {
            Environment.SetEnvironmentVariable("MAMBO_FAKE_DELAY_MS", "10");
            Environment.SetEnvironmentVariable("MAMBO_FAKE_FAILURE_RATE", "0");
        }
        if (Debug.LifetimeProbe.IsActive)
            UnhandledException += (_, failure) => Debug.LifetimeProbe.Record(failure.Exception);
        var services = externalHandoffSmoke
            ? Debug.ExternalHandoffSmoke.CreateServices(DispatcherQueue.GetForCurrentThread())
            : nativeOverlaySmoke
            ? Debug.NativeOverlaySmoke.CreateServices(DispatcherQueue.GetForCurrentThread())
            : BuildServices(fake);
#else
        var services = BuildServices(BackendServices.IsFakeMode(Program.Arguments, Environment.GetEnvironmentVariable("MAMBO_FAKE")));
#endif
        // 先解析退出协调器：它同时挂接 WinUI 异常日志。
        Program.MarkStartup("ServicesBuilt");
        var lifecycle = services.GetRequiredService<AppShutdownCoordinator>();
        Program.MarkStartup("BackendCreated");
        var main = new MainWindow(services);
        window = main;
#if MAMBO_DIAGNOSTICS
        if (startupSmoke)
            _ = Debug.StartupTimeline.RunProbeAsync(main, Environment.GetEnvironmentVariable("MAMBO_STARTUP_REPORT") ?? "");
#endif
        Program.MarkStartup("BeforeActivate");
        main.Activate();
        Program.MarkStartup("Activated");
        foreach (var warning in lifecycle.StartupWarnings)
            services.GetRequiredService<ToastService>().Show(ToastKind.Warning, warning.Message, duration: TimeSpan.FromSeconds(8));
        _ = services.GetRequiredService<ViewModels.AppUpdateViewModel>().CheckOnStartupAsync();
#if MAMBO_DIAGNOSTICS
        if (playerControlsSmoke)
        {
            var reportPath = Environment.GetEnvironmentVariable("MAMBO_PLAYER_CONTROLS_REPORT");
            if (string.IsNullOrWhiteSpace(reportPath))
                reportPath = Path.Combine(Path.GetTempPath(), "Mambo", "player-controls", Guid.NewGuid().ToString("N"), "report.json");
            _ = Debug.PlayerControlsSmoke.RunStandaloneAsync(main, reportPath);
        }
        else if (videoQualityUiSmoke)
        {
            // 设置、账号和缓存均为本进程内存假服务；报告也使用本轮独立目录。
            var reportPath = Environment.GetEnvironmentVariable("MAMBO_VIDEO_QUALITY_UI_REPORT");
            if (string.IsNullOrWhiteSpace(reportPath))
                reportPath = Path.Combine(Path.GetTempPath(), "Mambo", "video-quality-ui", Guid.NewGuid().ToString("N"), "app-report.json");
            _ = Debug.VideoQualityUiSmoke.RunAsync(main, reportPath);
        }
        else if (externalHandoffSmoke)
            _ = Debug.ExternalHandoffSmoke.RunAsync(main);
        else if (nativeOverlaySmoke)
            _ = Debug.NativeOverlaySmoke.RunAsync(main);
        else if (uiSmoke)
            _ = Debug.UiLabSmoke.RunAsync(main, Environment.GetEnvironmentVariable("MAMBO_UI_LAB_REPORT") ?? "");
        else if (bulletChatSmoke)
            _ = Debug.BulletChatSmoke.RunAsync(main, Environment.GetEnvironmentVariable("MAMBO_BULLET_CHAT_REPORT") ?? "");
#endif
    }
}
