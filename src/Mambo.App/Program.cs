using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Mambo.App;

public static class Program
{
    internal static Platform.SingleInstanceLifetime? Instance { get; private set; }
    internal static string[] Arguments { get; private set; } = [];
#if MAMBO_DIAGNOSTICS
    private static readonly Stopwatch Startup = Stopwatch.StartNew();
    private static readonly long ProcessAgeAtEntryMilliseconds = ReadProcessAge();
    internal static long UptimeMilliseconds => ProcessAgeAtEntryMilliseconds + Startup.ElapsedMilliseconds;
    internal static Dictionary<string, long>? StartupMilestones { get; private set; }
    private static long ReadProcessAge()
    {
        using var process = Process.GetCurrentProcess();
        return Math.Max(0, (long)(DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds - Startup.ElapsedMilliseconds);
    }
#endif

    // 只在启动专项中采集预定义阶段。记录过程不写文件，正式包在编译时移除调用。
    [Conditional("MAMBO_DIAGNOSTICS")]
    internal static void MarkStartup(string milestone)
    {
#if MAMBO_DIAGNOSTICS
        StartupMilestones?.TryAdd(milestone, UptimeMilliseconds);
#endif
    }

    [STAThread]
    private static void Main(string[] args)
    {
#if !MAMBO_DIAGNOSTICS
        // 正式版只支持 --fake。诊断入口被裁剪后，不能继续启动普通会话或激活已有窗口。
        if (Array.Exists(args, static arg => arg.StartsWith("--", StringComparison.Ordinal) && arg != "--fake"))
        {
            Environment.ExitCode = 2;
            return;
        }
#endif
        Arguments = args;
#if MAMBO_DIAGNOSTICS
        if (args.Contains("--startup-smoke", StringComparer.Ordinal))
        {
            StartupMilestones = new();
            MarkStartup("Entry");
        }
        if (args.Contains(Debug.PagedCardProbe.Argument, StringComparer.Ordinal))
        {
            Environment.ExitCode = args.Length == 1 ? Debug.PagedCardProbe.RunHeadless() : 2;
            return;
        }
#endif
        if (!Composition.UpdateBootstrap.CanStart()) return;
#if MAMBO_DIAGNOSTICS
        // This diagnostic client has no App, window, services or single-instance registration.
        // Reject malformed invocations without falling through to a normal application launch.
        if (args.Contains(Debug.NativeUiaProbe.Argument, StringComparer.Ordinal))
        {
            Environment.ExitCode = args.Length == 1
                ? Debug.NativeUiaProbe.RunHelperAsync().GetAwaiter().GetResult() : 2;
            return;
        }
        Debug.LifetimeProbe.Initialize(args);
#endif
        WinRT.ComWrappersSupport.InitializeComWrappers();
        using var instance = Platform.SingleInstanceLifetime.Register(args);
        if (instance is null) return;
        Instance = instance;
        MarkStartup("BeforeXaml");
        Application.Start(parameters =>
        {
            MarkStartup("XamlStarted");
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
#if MAMBO_DIAGNOSTICS
        Debug.LifetimeProbe.Mark("ApplicationStartReturned");
#endif
        Instance = null;
    }
}
