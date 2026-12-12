using System.Globalization;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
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
    private readonly DispatcherQueueTimer surfaceHold;
    private Pointer? surfacePointer;
    private Windows.Foundation.Point surfaceOrigin;
    private long surfaceGeneration;
    private long singleClickGeneration;
    private double? rateBeforeHold;
    private bool suppressSurfaceTap;

    private void OnSingleClick(DispatcherQueueTimer sender, object args)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !IsLoaded) return;
        var current = session.Snapshot;
        if (!ViewModel.CanControl || current.Phase != PlayerPhase.Playing || current.EntryGeneration != singleClickGeneration) return;
        Run(() => session.SetPausedAsync(!current.IsPaused, current.EntryGeneration, lifetime.Token));
    }

    private void OnEpisodePanelPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (disposed || presentationFrozen) return;
        pointerInside = false;
        UpdateCursor();
    }

    private void OnSurfacePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        pointerInside = true;
        Activity();
        if (surfacePointer is null || !surfaceHold.IsRunning || surfacePointer.PointerId != e.Pointer.PointerId) return;
        var position = e.GetCurrentPoint(InputSurface).Position;
        if (Math.Abs(position.X - surfaceOrigin.X) > 8 || Math.Abs(position.Y - surfaceOrigin.Y) > 8)
            CancelSurfaceInput();
    }

    private void OnSurfacePointerEntered(object sender, PointerRoutedEventArgs e) => pointerInside = true;
    private void OnSurfacePointerExited(object sender, PointerRoutedEventArgs e) => pointerInside = false;

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive || surfacePointer is not null) return;
        var point = e.GetCurrentPoint(InputSurface);
        if (!point.Properties.IsPrimary || !point.Properties.IsLeftButtonPressed) return;
        singleClick.Stop();
        suppressSurfaceTap = HasOpenMenu || !ViewModel.CanControl;
        pointerPressed = true;
        Activity();
        Focus(FocusState.Programmatic);
        if (suppressSurfaceTap || ViewModel.IsExternal || !InputSurface.CapturePointer(e.Pointer)) return;
        surfacePointer = e.Pointer;
        surfaceOrigin = point.Position;
        surfaceGeneration = ViewModel.Snapshot.EntryGeneration;
        surfaceHold.Start();
    }

    private void OnSurfaceHold(DispatcherQueueTimer sender, object args)
    {
        if (surfacePointer is null) return;
        // WinUI 在松手时仍可能派发 Tapped；只吞掉本次按压，不屏蔽随后的新点击。
        suppressSurfaceTap = true;
        var snapshot = session.Snapshot;
        if (!window.IsActive || snapshot.Phase != PlayerPhase.Playing || snapshot.IsPaused ||
            snapshot.EntryGeneration != surfaceGeneration || snapshot.PlaybackRate >= 2) return;

        // 会话串行接收命令。先记下原速，松手时即使加速尚未回报也能按顺序恢复。
        rateBeforeHold = snapshot.PlaybackRate;
        Run(async () =>
        {
            await session.SetRateAsync(2, lifetime.Token);
            if (rateBeforeHold is not null) ShowKeyHint("2× 快进中", untilRelease: true);
        });
    }

    private void EndSurfacePress(bool restoreRate = true)
    {
        surfaceHold.Stop();
        surfacePointer = null;
        pointerPressed = false;
        if (rateBeforeHold is not { } rate) return;
        rateBeforeHold = null;
        if (hintUntil is null) KeyHint.Visibility = Visibility.Collapsed;
        if (restoreRate && session.Snapshot.Phase is not (PlayerPhase.Closing or PlayerPhase.Closed))
            Run(() => session.SetRateAsync(rate, lifetime.Token));
    }

    private void CancelSurfaceInput(bool restoreRate = true)
    {
        singleClick.Stop();
        if (surfacePointer is not { } pointer) return;
        suppressSurfaceTap = true;
        EndSurfacePress(restoreRate);
        InputSurface.ReleasePointerCapture(pointer);
    }

    private void OnSurfaceTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = suppressSurfaceTap || HandleSurfaceTap();
    }

    private bool HandleSurfaceTap()
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl || Environment.TickCount64 < ignoreTapUntil) return false;
        Activity();
        singleClick.Stop();
        singleClickGeneration = ViewModel.Snapshot.EntryGeneration;
        singleClick.Start();
        return true;
    }

    private void OnSurfaceDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (suppressSurfaceTap || Environment.TickCount64 < ignoreTapUntil) { e.Handled = true; return; }
        HandleSurfaceDoubleTap();
        e.Handled = true;
    }

    private void HandleSurfaceDoubleTap()
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        CancelSurfaceInput();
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
        if (HandleKey(e.Key, alt, control, e.KeyStatus.WasKeyDown)) e.Handled = true;
    }

    internal bool HandleKey(VirtualKey key, bool alt, bool control, bool wasKeyDown)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return false;
        TrackCommand(Task.CompletedTask);
        if (alt && key == VirtualKey.Right) return true; // 播放中屏蔽外壳的前进导航。
        if (PlayerShortcuts.Find(key, alt, control) is not { } shortcut) return false;
        var action = shortcut.Action;
        var closingShortcuts = action == PlayerAction.Shortcuts && ReferenceEquals(openMenuContent, ShortcutsPanel);
        // 编辑控件保留输入。只有窗口操作和速查表自身的关闭键可优先处理。
        if (action is not (PlayerAction.Fullscreen or PlayerAction.Dismiss or PlayerAction.Close) &&
            !closingShortcuts && (IsEditingControlFocused() || !ViewModel.CanControl)) return false;
        if (wasKeyDown && !shortcut.CanRepeat) return true;
        if (action == PlayerAction.Fullscreen) { HideMenus(restoreFocus: false, animate: false); window.ToggleFullscreen(); return true; }
        if (action == PlayerAction.Dismiss)
        {
            if (HasOpenMenu)
            {
                if (!ReferenceEquals(openMenuContent, SubtitlesPanel) || !SubtitlesPanel.CloseFontDropdown()) HideMenus();
            }
            else if (VolumePopup.Visibility == Visibility.Visible) CloseVolume();
            else if (window.IsPictureInPicture) window.ExitPictureInPicture();
            else if (window.IsFullscreen) window.ExitFullscreen();
            else TrackCommand(CloseAsync());
            return true;
        }
        switch (action)
        {
            case PlayerAction.Close: TrackCommand(CloseAsync()); break;
            case PlayerAction.Shortcuts when ShortcutsButton.Visibility == Visibility.Visible:
                if (closingShortcuts) HideMenus();
                else ShowMenu(ShortcutsButton);
                break;
            case PlayerAction.Pause: Activity(); Run(() => session.TogglePauseAsync(lifetime.Token)); break;
            case PlayerAction.Mute:
                var muted = !ViewModel.Snapshot.IsMuted;
                ShowKeyHint(muted ? "已静音" : "已取消静音");
                Run(() => session.SetMutedAsync(muted, lifetime.Token));
                break;
            case PlayerAction.SeekBackward: ShowKeyHint("−5 秒"); SeekRelative(-5); break;
            case PlayerAction.SeekForward: ShowKeyHint("+5 秒"); SeekRelative(5); break;
            case PlayerAction.VolumeUp: ChangeVolume(5); break;
            case PlayerAction.VolumeDown: ChangeVolume(-5); break;
            case PlayerAction.CycleSubtitle: CycleTrack(TrackKind.Subtitle); break;
            case PlayerAction.CycleAudio: CycleTrack(TrackKind.Audio); break;
            case PlayerAction.BulletChat when !window.IsPictureInPicture: ToggleBulletChat(); break;
            // 选集开关在标题栏，播放器的 Tab 循环到不了；键盘靠这个键。全屏时选集栏本来就不显示，不改偏好。
            case PlayerAction.Episodes when ViewModel.ShowEpisodePanelSlot && !window.IsImmersive: ToggleEpisodePanel(animate: true); break;
            case PlayerAction.FrameBackward: Run(() => session.StepFrameAsync(FrameStepDirection.Backward, lifetime.Token)); break;
            case PlayerAction.FrameForward: Run(() => session.StepFrameAsync(FrameStepDirection.Forward, lifetime.Token)); break;
            case PlayerAction.Slower: ChangeRate(-1); break;
            case PlayerAction.Faster: ChangeRate(1); break;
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
        if (window.IsPictureInPicture) return false;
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

    private void ShowKeyHint(string text, bool untilRelease = false)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        StopHintAnimation();
        KeyHintLabel.Text = text;
        KeyHint.Opacity = 1;
        ElementCompositionPreview.GetElementVisual(KeyHint).Opacity = 1;
        KeyHint.Visibility = Visibility.Visible;
        hintUntil = untilRelease ? null : Environment.TickCount64 + 1200;
        hintFading = false;
    }

    private void UpdateKeyHint()
    {
        if (disposed || presentationFrozen || !KeyHintVisible || hintFading || hintUntil is not { } until) return;
        var remaining = until - Environment.TickCount64;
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
        if (draggingSeek)
        {
            // 与指针共用滑块的预览，松手时由 CommitSeek 统一提交。
            SeekSlider.Value = Math.Clamp(SeekSlider.Value + seconds, SeekSlider.Minimum, SeekSlider.Maximum);
            return;
        }
        var position = ViewModel.ClampPosition(ViewModel.DisplayPositionTicks + (long)(seconds * TimeSpan.TicksPerSecond));
        ViewModel.PreviewSeek(TimeSpan.FromTicks(position).TotalSeconds);
        ViewModel.CommitSeekPreview();
        Run(() => session.SeekAsync(TimeSpan.FromTicks(position), ViewModel.Snapshot.EntryGeneration, lifetime.Token), cancelSeekOnError: true);
    }

    private void ChangeRate(int direction)
    {
        var rate = rateBeforeHold ?? ViewModel.Snapshot.PlaybackRate;
        CancelSurfaceInput(restoreRate: false);
        var selected = direction > 0 ? Rates.FirstOrDefault(r => r > rate + .001, Rates[^1]) : Rates.LastOrDefault(r => r < rate - .001, Rates[0]);
        Run(() => session.SetRateAsync(selected, lifetime.Token));
        ShowKeyHint(selected.ToString("0.##", CultureInfo.InvariantCulture) + "×");
    }

    private void CycleTrack(TrackKind kind)
    {
        var snapshot = ViewModel.Snapshot;
        var next = snapshot.NextTrack(kind);
        var subtitle = kind == TrackKind.Subtitle;
        if (!subtitle && next is null) { ShowKeyHint("这个文件没有可选音轨"); return; }
        SelectTrack(next?.Id, subtitle, snapshot.EntryGeneration);
        ShowKeyHint((subtitle ? "字幕：" : "音轨：") + (next?.Label ?? "关闭"));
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
