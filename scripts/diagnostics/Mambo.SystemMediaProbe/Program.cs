using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Mambo.App.Platform;
using Windows.Media;
using Windows.Media.Control;

namespace Mambo.SystemMediaProbe;

/// <summary>只操作本进程的隐藏 HWND 和唯一 AppUserModelID，不发送全局媒体键。</summary>
internal static partial class Program
{
    [STAThread]
    private static int Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var appId = $"Mambo.SystemMediaProbe.{Guid.NewGuid():N}";
        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(appId));
        var hwnd = CreateWindowExW(0, "STATIC", "Mambo.SystemMediaProbe", 0, 0, 0, 10, 10, 0, 0, 0, 0);
        if (hwnd == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var native = SystemMediaTransportControlsInterop.GetForWindow(hwnd);
            var received = new ConcurrentQueue<MediaButton>();
            var pending = new ConcurrentQueue<MediaButton>();
            using (var controls = new WindowsMediaSession(hwnd, pending.Enqueue))
            {
                controls.Publish(new(false, false, true));
                Check(native.IsEnabled && native.IsPlayEnabled && native.IsPauseEnabled && !native.IsPreviousEnabled &&
                    native.IsNextEnabled && native.PlaybackStatus == MediaPlaybackStatus.Playing, "首集状态");
                Check(native.DisplayUpdater.VideoProperties.Title == "Mambo", "锁屏标题");
                controls.Publish(new(true, true, true));
                Check(native.IsPreviousEnabled && native.PlaybackStatus == MediaPlaybackStatus.Paused, "暂停状态");
                Console.WriteLine("隐藏窗口 SMTC 状态验证通过。");
                var test = Task.Run(() => SendToSelfAsync(appId, received));
                var deadline = Environment.TickCount64 + 10000;
                while (!test.IsCompleted && Environment.TickCount64 < deadline)
                {
                    Pump();
                    while (pending.TryDequeue(out var button))
                    {
                        if (button is MediaButton.Play or MediaButton.Pause)
                            controls.Publish(new(button == MediaButton.Pause, true, true));
                        received.Enqueue(button);
                    }
                    Thread.Sleep(10);
                }
                Check(test.IsCompleted, "回环超时");
                test.GetAwaiter().GetResult();
                controls.Publish(new(false, true, false));
                Check(!native.IsNextEnabled && native.PlaybackStatus == MediaPlaybackStatus.Playing, "末集状态");
            }
            Check(!native.IsEnabled && native.PlaybackStatus == MediaPlaybackStatus.Closed &&
                !native.IsPlayEnabled && !native.IsPauseEnabled && !native.IsPreviousEnabled && !native.IsNextEnabled, "关闭状态");
            Console.WriteLine("本进程播放、暂停、上下一集回环和关闭验证通过。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"SMTC 验证失败 {error.GetType().Name} 0x{error.HResult:X8} {error.Message}");
            return 1;
        }
        finally { _ = DestroyWindow(hwnd); }
    }

    private static async Task SendToSelfAsync(string appId, ConcurrentQueue<MediaButton> received)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        for (var i = 0; i < 80; i++)
        {
            var target = manager.GetSessions().FirstOrDefault(s => s.SourceAppUserModelId == appId);
            if (target is not null)
            {
                await VerifyAsync(await target.TryPlayAsync(), MediaButton.Play);
                await VerifyAsync(await target.TryPauseAsync(), MediaButton.Pause);
                await VerifyAsync(await target.TrySkipPreviousAsync(), MediaButton.Previous);
                await VerifyAsync(await target.TrySkipNextAsync(), MediaButton.Next);
                return;
            }
            await Task.Delay(50);
        }
        throw new InvalidOperationException("系统没有列出探针的独立媒体会话。");

        async Task VerifyAsync(bool accepted, MediaButton button)
        {
            Check(accepted, $"{button} 请求");
            for (var j = 0; j < 50 && received.IsEmpty; j++) await Task.Delay(20);
            Check(received.TryDequeue(out var actual), $"{button} 回调超时");
            Check(actual == button, $"{button} 回调，收到 {actual}");
        }
    }

    private static void Check(bool success, string stage)
    {
        if (!success) throw new InvalidOperationException(stage);
    }

    private static unsafe void Pump()
    {
        var message = stackalloc byte[64];
        while (PeekMessageW(message, 0, 0, 0, 1) != 0) DispatchMessageW(message);
    }

    [LibraryImport("shell32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [LibraryImport("user32")]
    private static partial int DestroyWindow(nint hwnd);
    [LibraryImport("user32")]
    private static unsafe partial int PeekMessageW(byte* message, nint hwnd, uint min, uint max, uint remove);
    [LibraryImport("user32")]
    private static unsafe partial nint DispatchMessageW(byte* message);
}
