using Mambo.Core.Playback;
using Mambo.Player.LibMpv;
using Xunit;

namespace Mambo.Player.Tests;

public sealed class MpvNativeTests
{
    private static bool HasLibrary => File.Exists(Path.Combine(AppContext.BaseDirectory, "mpv", "libmpv-2.dll"));

    [Fact]
    public void RuntimeProbeSupportsComposition()
    {
        Assert.SkipUnless(HasLibrary, "没有 libmpv DLL，跳过真实组件验证。");
        var result = MpvRuntime.Probe();
        Assert.True(result.Available, result.Message);
        Assert.True(result.ApiVersion >= 0x00020005);
    }

    [Fact]
    public async Task HeadlessLoadReturnsEntryIdAndCopiesEvents()
    {
        Assert.SkipUnless(HasLibrary, "没有 libmpv DLL，跳过真实组件验证。");
        await using var player = new MpvCore(1280, 720, headless: true);
        var entry = await player.LoadFileAsync("av://lavfi:testsrc=size=128x72:rate=24", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(entry >= 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loaded = false;
        var started = false;
        await foreach (var message in player.Messages.ReadAllAsync(timeout.Token))
        {
            if (message is MpvMessage.StartFile start) { Assert.Equal(entry, start.EntryId); started = true; }
            if (message is MpvMessage.FileLoaded) loaded = true;
            if (message is MpvMessage.PlaybackRestart) break;
            Assert.IsNotType<MpvMessage.Failure>(message);
        }
        Assert.True(loaded);
        Assert.True(started);
        Assert.IsType<MpvValue.Map>(player.GetProperty("track-list") is MpvValue.Array array ? array.Values[0] : null);
        player.SetProperty("pause", true);
        await player.CommandAsync("seek", "0", "absolute");
    }

    [Fact]
    public void CopiedNodeValuesSurviveReleaseOfNativeStorage()
    {
        MpvValue? copy;
        using (var owner = new MpvNodeBuilder())
        {
            var node = owner.Build(new MpvValue.Array([
                new MpvValue.Map(new Dictionary<string, MpvValue?> { ["标题"] = new MpvValue.Text("演示"), ["空"] = null }),
                new MpvValue.WholeNumber(9007199254740993L),
            ]));
            copy = MpvNodeReader.Read(node);
        }
        var values = Assert.IsType<MpvValue.Array>(copy).Values;
        var map = Assert.IsType<MpvValue.Map>(values[0]).Values;
        Assert.Equal(new MpvValue.Text("演示"), map["标题"]);
        Assert.Null(map["空"]);
        Assert.Equal(new MpvValue.WholeNumber(9007199254740993L), values[1]);
    }

    [Fact]
    public async Task RepeatedDisposeIsSafeAndClosedPlayerRejectsCommands()
    {
        Assert.SkipUnless(HasLibrary, "没有 libmpv DLL，跳过真实组件验证。");
        await CreateAndDisposeAsync();
    }

    private static async Task CreateAndDisposeAsync()
    {
        var player = new MpvCore(128, 72, headless: true);
        await player.DisposeAsync();
        await player.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => player.SetProperty("pause", true));
    }

    [Fact]
    public async Task MeasuresHandlesOverTwentyNativeLifetimes()
    {
        Assert.SkipUnless(HasLibrary, "没有 libmpv DLL，跳过真实组件验证。");
        var path = Environment.GetEnvironmentVariable("MAMBO_NATIVE_LIFECYCLE_REPORT");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(path), "通过原生生命周期诊断采集句柄变化。");
        await CreateAndDisposeAsync();
        var before = Mambo.App.Debug.HandleDiagnostics.Capture();
        for (var i = 0; i < 20; i++) await CreateAndDisposeAsync();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var immediate = Mambo.App.Debug.HandleDiagnostics.Capture();
        // 系统组件可能延迟关闭句柄，同时记录释放现场和空闲后的读数。
        var token = TestContext.Current.CancellationToken;
        await Task.Delay(TimeSpan.FromSeconds(6), token);
        var settled = Mambo.App.Debug.HandleDiagnostics.Capture();
        Assert.NotEmpty(before);
        Assert.NotEmpty(immediate);
        Assert.NotEmpty(settled);
        var kinds = before.Keys.Union(immediate.Keys).Union(settled.Keys).Order(StringComparer.Ordinal);
        var rows = kinds.Select(kind =>
            $"{kind},{before.GetValueOrDefault(kind)},{immediate.GetValueOrDefault(kind)},{settled.GetValueOrDefault(kind)}");
        await File.WriteAllLinesAsync(path, rows.Prepend("kind,before,immediate,after6s"), token);
    }
}
