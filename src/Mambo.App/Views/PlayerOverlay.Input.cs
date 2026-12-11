using System.Globalization;
using Mambo.App.Themes;
using Mambo.Core.Contracts;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using VirtualKey = Windows.System.VirtualKey;

namespace Mambo.App.Views;

public sealed partial class PlayerOverlay
{
    private void OnSingleClick(DispatcherQueueTimer sender, object args)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !IsLoaded) return;
        if (ViewModel.CanControl) Run(() => session.TogglePauseAsync(lifetime.Token));
    }

    private void OnEpisodePanelPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (disposed || presentationFrozen) return;
        pointerInside = false;
        UpdateCursor();
    }

    private void OnSurfacePointerMoved(object sender, PointerRoutedEventArgs e) { pointerInside = true; Activity(); }
    private void OnSurfacePointerEntered(object sender, PointerRoutedEventArgs e) => pointerInside = true;
    private void OnSurfacePointerExited(object sender, PointerRoutedEventArgs e) => pointerInside = false;

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        if (!e.GetCurrentPoint(InputSurface).Properties.IsLeftButtonPressed) return;
        pointerPressed = true;
        Activity();
        Focus(FocusState.Programmatic);
    }

    private void OnSurfacePointerReleased(object sender, PointerRoutedEventArgs e) => pointerPressed = false;

    private void OnSurfaceTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = HandleSurfaceTap();
    }

    private bool HandleSurfaceTap()
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl || Environment.TickCount64 < ignoreTapUntil) return false;
        Activity();
        singleClick.Stop();
        singleClick.Start();
        return true;
    }

    private void OnSurfaceDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (Environment.TickCount64 < ignoreTapUntil) { e.Handled = true; return; }
        HandleSurfaceDoubleTap();
        e.Handled = true;
    }

    private void HandleSurfaceDoubleTap()
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        singleClick.Stop();
        ignoreTapUntil = Environment.TickCount64 + 300;
        if (ViewModel.CanControl) window.ToggleFullscreen();
    }

    private void OnAnyPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsXButton1Pressed) { HandleMouseButton(back: true); e.Handled = true; }
        else if (properties.IsXButton2Pressed) { HandleMouseButton(back: false); e.Handled = true; }
    }

    private void HandleMouseButton(bool back) => TrackCommand(back ? CloseAsync() : Task.CompletedTask);

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        if (e.Key == VirtualKey.Space && e.OriginalSource is DependencyObject source &&
            (HasOpenMenu && IsWithin(source, MenuContent) || IsMenuButton(source))) return;
        // Tab reveals the controls before normal focus navigation; the episode panel is not a focus trap.
        if (e.Key == VirtualKey.Tab)
        {
            Activity();
            var reverse = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            if (HandleVolumeTab(reverse)) { e.Handled = true; return; }
        }
        var alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        var control = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (HandleKey(e.Key, alt, control)) e.Handled = true;
    }

    internal bool HandleKey(VirtualKey key, bool alt, bool control)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return false;
        TrackCommand(Task.CompletedTask);
        if (key == VirtualKey.F11) { HideMenus(restoreFocus: false, animate: false); window.ToggleFullscreen(); return true; }
        if (key == VirtualKey.Escape)
        {
            if (HasOpenMenu)
            {
                if (!ReferenceEquals(openMenuContent, SubtitlesPanel) || !SubtitlesPanel.CloseFontDropdown()) HideMenus();
            }
            else if (VolumePopup.Visibility == Visibility.Visible) CloseVolume();
            else if (window.IsFullscreen) window.ExitFullscreen();
            else TrackCommand(CloseAsync());
            return true;
        }
        if (alt && key == VirtualKey.Left) { TrackCommand(CloseAsync()); return true; }
        if (alt && key == VirtualKey.Right) return true;
        // 文本、下拉选择与编辑滑块使用自己的按键；播放进度条仍使用播放快捷键。
        if (IsEditingControlFocused()) return false;
        if (alt || control) return false;
        if (!ViewModel.CanControl) return false;
        switch (key)
        {
            case VirtualKey.Space: Activity(); Run(() => session.TogglePauseAsync(lifetime.Token)); break;
            case VirtualKey.M:
                var muted = !ViewModel.Snapshot.IsMuted;
                ShowKeyHint(muted ? "已静音" : "已取消静音");
                Run(() => session.SetMutedAsync(muted, lifetime.Token));
                break;
            case VirtualKey.Left: ShowKeyHint("−5 秒"); SeekRelative(-5); break;
            case VirtualKey.Right: ShowKeyHint("+5 秒"); SeekRelative(5); break;
            case VirtualKey.Up: ChangeVolume(5); break;
            case VirtualKey.Down: ChangeVolume(-5); break;
            case VirtualKey.C: CycleSubtitles(); break;
            case VirtualKey.V: CycleAudio(); break;
            case VirtualKey.D: ToggleBulletChat(); break;
            // 选集开关在标题栏，播放器的 Tab 循环到不了；键盘靠这个键。全屏时选集栏本来就不显示，不改偏好。
            case VirtualKey.E when ViewModel.HasEpisodes && !window.IsFullscreen: ToggleEpisodePanel(animate: true); break;
            case (VirtualKey)188: Run(() => session.StepFrameAsync(FrameStepDirection.Backward, lifetime.Token)); break;
            case (VirtualKey)190: Run(() => session.StepFrameAsync(FrameStepDirection.Forward, lifetime.Token)); break;
            case (VirtualKey)219: ChangeRate(-1); break;
            case (VirtualKey)221: ChangeRate(1); break;
            default: return false;
        }
        return true;
    }

    private bool IsEditingControlFocused()
    {
        var focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        for (var current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            // 进度条获得焦点后仍按 5 秒跳转，并允许空格暂停；Home/End 等未映射键留给 Slider。
            if (ReferenceEquals(current, SeekSlider)) return false;
            if (ReferenceEquals(current, MenuContent) || current is TextBox or PasswordBox or AutoSuggestBox or ComboBox or Slider or ColorPicker or CheckBox) return true;
            if (ReferenceEquals(current, this)) break;
        }
        return false;
    }

    // 覆盖层不在按钮组的视觉顺序内，显式连接静音、滑块和全屏的双向 Tab 顺序。
    internal bool HandleVolumeTab(bool reverse)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl || XamlRoot is null) return false;
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (IsWithin(focused, VolumeSlider))
        {
            var moved = (reverse ? MuteButton : FullscreenButton).Focus(FocusState.Keyboard);
            if (moved && !reverse) CloseVolume();
            return moved;
        }
        // 鼠标仍悬停时，向前离开全屏按钮也不再遍历 Chrome 末尾的覆盖层。
        if (!reverse && IsWithin(focused, FullscreenButton)) CloseVolume();
        if ((!reverse && IsWithin(focused, MuteButton)) || (reverse && IsWithin(focused, FullscreenButton)))
        {
            SetVolumeOpen(true);
            return VolumeSlider.Focus(FocusState.Keyboard);
        }
        return false;
    }

    private void ChangeVolume(double delta)
    {
        var volume = Math.Clamp(ViewModel.Volume + delta, 0, 100);
        ShowKeyHint("音量 " + volume.ToString("0", CultureInfo.InvariantCulture) + "%");
        Run(() => session.SetVolumeAsync(volume, lifetime.Token));
    }

    private void ShowKeyHint(string text)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        StopHintAnimation();
        KeyHintLabel.Text = text;
        KeyHint.Opacity = 1;
        ElementCompositionPreview.GetElementVisual(KeyHint).Opacity = 1;
        KeyHint.Visibility = Visibility.Visible;
        hintUntil = Environment.TickCount64 + 1200;
        hintFading = false;
    }

    private void UpdateKeyHint()
    {
        if (disposed || presentationFrozen || !KeyHintVisible || hintFading) return;
        var remaining = hintUntil - Environment.TickCount64;
        if (remaining > Motion.Exit.TotalMilliseconds) return;
        if (!motionObserver.AnimationsEnabled || !window.IsActive)
        {
            if (remaining <= 0) KeyHint.Visibility = Visibility.Collapsed;
            return;
        }
        hintFading = true;
        var visual = ElementCompositionPreview.GetElementVisual(KeyHint);
        hintAnimation = visual.Compositor.CreateScalarKeyFrameAnimation();
        hintEasing = Motion.CreateEasing(visual.Compositor, Motion.EaseIn);
        hintAnimation.InsertKeyFrame(1, 0, hintEasing);
        hintAnimation.Duration = Motion.Exit;
        hintBatch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        hintBatch.Completed += OnHintCompleted;
        visual.StartAnimation("Opacity", hintAnimation);
        hintBatch.End();
    }

    private void OnHintCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (disposed || presentationFrozen || !ReferenceEquals(sender, hintBatch)) return;
        SettleHint();
    }

    private void StopHintAnimation()
    {
        ElementCompositionPreview.GetElementVisual(KeyHint).StopAnimation("Opacity");
        if (hintBatch is not null)
        {
            hintBatch.Completed -= OnHintCompleted;
            hintBatch.Dispose();
            hintBatch = null;
        }
        hintAnimation?.Dispose();
        hintAnimation = null;
        hintEasing?.Dispose();
        hintEasing = null;
    }

    private void SettleHint()
    {
        StopHintAnimation();
        if (hintFading) KeyHint.Visibility = Visibility.Collapsed;
        hintFading = false;
        KeyHint.Opacity = 1;
        ElementCompositionPreview.GetElementVisual(KeyHint).Opacity = 1;
    }

    private void SeekRelative(double seconds)
    {
        var position = ViewModel.ClampPosition(ViewModel.DisplayPositionTicks + (long)(seconds * TimeSpan.TicksPerSecond));
        ViewModel.PreviewSeek(TimeSpan.FromTicks(position).TotalSeconds);
        ViewModel.CommitSeekPreview();
        Run(() => session.SeekAsync(TimeSpan.FromTicks(position), lifetime.Token), cancelSeekOnError: true);
    }

    private void ChangeRate(int direction)
    {
        var rate = ViewModel.Snapshot.PlaybackRate;
        var selected = direction > 0 ? Rates.FirstOrDefault(r => r > rate + .001, Rates[^1]) : Rates.LastOrDefault(r => r < rate - .001, Rates[0]);
        Run(() => session.SetRateAsync(selected, lifetime.Token));
        ShowKeyHint(selected.ToString("0.##", CultureInfo.InvariantCulture) + "×");
    }

    private void CycleSubtitles()
    {
        var tracks = ViewModel.Snapshot.SubtitleTracks;
        var index = -1;
        for (var i = 0; i < tracks.Length; i++) if (tracks[i].Id == ViewModel.Snapshot.SelectedSubtitleTrackId) index = i;
        var next = index + 1 < tracks.Length ? tracks[index + 1] : null;
        var generation = ViewModel.Snapshot.EntryGeneration;
        Run(() => session.SelectSubtitleTrackAsync(next?.Id, generation, lifetime.Token));
        ShowKeyHint("字幕：" + (next?.Label ?? "关闭"));
    }

    private void CycleAudio()
    {
        var tracks = ViewModel.Snapshot.AudioTracks;
        if (tracks.IsEmpty) { ShowKeyHint("这个文件没有可选音轨"); return; }
        var index = -1;
        for (var i = 0; i < tracks.Length; i++) if (tracks[i].Id == ViewModel.Snapshot.SelectedAudioTrackId) index = i;
        var next = tracks[(index + 1) % tracks.Length];
        var generation = ViewModel.Snapshot.EntryGeneration;
        Run(() => session.SelectAudioTrackAsync(next.Id, generation, lifetime.Token));
        ShowKeyHint("音轨：" + next.Label);
    }

    private bool CanReceiveSubtitleFiles => !disposed && !presentationFrozen && !closing && !transitionActive &&
        ViewModel.Snapshot.EngineKind == EngineKind.Embedded && ViewModel.Snapshot.CanImportSubtitles;

    private void OnSubtitleDragOver(object sender, DragEventArgs args)
    {
        args.AcceptedOperation = CanReceiveSubtitleFiles && args.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy : DataPackageOperation.None;
        args.Handled = true;
    }

    private async void OnSubtitleDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (!CanReceiveSubtitleFiles || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        // 在系统异步交付文件列表前绑定账号、条目与操作代际；演示会话连路径也不读取。
        var context = session.BeginSubtitleImport();
        if (context is null) return;
        var deferral = args.GetDeferral();
        var token = lifetime.Token;
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            if (token.IsCancellationRequested) return;
            // 保留原始批次的成员数和顺序。Core 根据原始数量判断“单个无编号文件”，
            // 目录、无路径附件和不支持格式不能在 UI 被删掉后意外变成单文件导入。
            var files = items.Select(item => new LocalSubtitleFile(item is StorageFile file ? file.Path : "")).ToArray();
            if (files.Length > 0) await session.ImportSubtitlesAsync(context, files, token);
        }
        catch (Exception error) when (error is AppException or OperationCanceledException or IOException or UnauthorizedAccessException or
            System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException)
        {
            // 导入全程静默；不转交普通播放 Toast，也不输出原始系统异常或源路径。
        }
        finally { deferral.Complete(); }
    }
}
