using System.Text.Json;
using System.Text.Json.Serialization;
using Mambo.App.Composition;

namespace Mambo.App.Debug;

/// <summary>记录退出阶段。只在假会话附带堆栈，真实启动只写固定阶段、异常类型与错误码。</summary>
internal static class LifetimeProbe
{
    private static string? reportPath;
    private static bool includeStack;
    private static readonly LifetimeReport Report = new();
    internal static bool IsActive => reportPath is not null;

    internal static void Initialize(string[] args)
    {
        if (args.Contains("--startup-smoke", StringComparer.Ordinal) &&
            Environment.GetEnvironmentVariable("MAMBO_STARTUP_REPORT") is { Length: > 0 } path)
        {
            reportPath = Path.ChangeExtension(path, ".lifetime.json");
            return; // 首次写入在首屏测量之后，避免把诊断文件 I/O 计入启动耗时。
        }
        if (!BackendServices.IsFakeMode(args, Environment.GetEnvironmentVariable("MAMBO_FAKE"))) return;
        var directory = Environment.GetEnvironmentVariable("MAMBO_FAKE_LIFETIME_REPORT_DIR");
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        reportPath = Path.Combine(directory, "process-" + Environment.ProcessId + ".json");
        includeStack = true;
        Mark("Entry");
    }

    internal static void Mark(string stage)
    {
        if (reportPath is null) return;
        Report.Stages.Add(stage);
        Save();
    }

    internal static void Record(Exception error)
    {
        if (reportPath is null || Report.ErrorKind.Length != 0) return;
        Report.ErrorKind = error.GetType().Name;
        Report.HResult = error.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
        if (includeStack) Report.ErrorStack = error.StackTrace ?? "";
        Save();
    }

    private static void Save()
    {
        try { File.WriteAllText(reportPath!, JsonSerializer.Serialize(Report, LifetimeJsonContext.Default.LifetimeReport)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal sealed class LifetimeReport
{
    public List<string> Stages { get; set; } = [];
    public string ErrorKind { get; set; } = "";
    public string HResult { get; set; } = "";
    public string ErrorStack { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(LifetimeReport))]
internal sealed partial class LifetimeJsonContext : JsonSerializerContext;
