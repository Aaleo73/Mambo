using Windows.Media;

namespace Mambo.App.Platform;

/// <summary>使用 Windows SDK 的 C#/WinRT 桌面投影，主窗口不依赖 CoreWindow 或包标识。</summary>
internal sealed class WindowsMediaSession(nint hwnd, Action<MediaButton> onButton) : ISystemMediaSession
{
    private readonly SystemMediaTransportControls controls = SystemMediaTransportControlsInterop.GetForWindow(hwnd);
    private bool subscribed;

    public void Publish(MediaControlState state)
    {
        if (!subscribed)
        {
            controls.ButtonPressed += OnButtonPressed;
            subscribed = true;
            controls.IsPlayEnabled = true;
            controls.IsPauseEnabled = true;
            var display = controls.DisplayUpdater;
            display.ClearAll();
            display.Type = MediaPlaybackType.Video;
            display.VideoProperties.Title = "Mambo";
            display.Update();
        }
        controls.IsPreviousEnabled = state.CanPrevious;
        controls.IsNextEnabled = state.CanNext;
        controls.PlaybackStatus = state.Paused ? MediaPlaybackStatus.Paused : MediaPlaybackStatus.Playing;
        controls.IsEnabled = true;
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        // 回调可能来自任意线程，仅复制按钮值，绝不在此读取播放页或 WinUI 窗口。
        try
        {
            switch (args.Button)
            {
                case SystemMediaTransportControlsButton.Play: onButton(MediaButton.Play); break;
                case SystemMediaTransportControlsButton.Pause: onButton(MediaButton.Pause); break;
                case SystemMediaTransportControlsButton.Previous: onButton(MediaButton.Previous); break;
                case SystemMediaTransportControlsButton.Next: onButton(MediaButton.Next); break;
            }
        }
        catch (Exception) { } // 调度器或原生回调参数可能已随窗口失效。
    }

    public void Dispose()
    {
        if (!subscribed) return;
        subscribed = false;
        // 每步独立收尾，窗口失效时任一 WinRT 调用都可能失败。
        try { controls.ButtonPressed -= OnButtonPressed; } catch (Exception) { }
        try { controls.IsEnabled = false; } catch (Exception) { }
        try { controls.PlaybackStatus = MediaPlaybackStatus.Closed; } catch (Exception) { }
        try
        {
            controls.IsPlayEnabled = controls.IsPauseEnabled = false;
            controls.IsPreviousEnabled = controls.IsNextEnabled = false;
        }
        catch (Exception) { }
        try
        {
            var display = controls.DisplayUpdater;
            display.ClearAll();
            display.Update();
        }
        catch (Exception) { }
    }
}
