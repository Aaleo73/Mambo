using System.Globalization;
using System.Numerics;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Mambo.Core.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using WinRT;

namespace Mambo.App.Views;

public sealed partial class PlayerOverlay
{
    private void UpdateControls(bool positionOnly = false)
    {
        if (disposed || presentationFrozen) return;
        settingControls = true;
        try
        {
            if (!draggingSeek) SeekSlider.Value = Math.Clamp(ViewModel.PositionSeconds, 0, SeekSlider.Maximum);
            if (!positionOnly && !dragVolume) VolumeSlider.Value = ViewModel.Volume;
        }
        finally { settingControls = false; }
    }

    private void OnSeekPressed(object sender, PointerRoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl || !e.GetCurrentPoint(SeekSlider).Properties.IsLeftButtonPressed) return;
        BeginSeek();
    }

    private void BeginSeek()
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl) return;
        seekEditVersion++;
        draggingSeek = true;
        pointerPressed = true;
        Activity();
        ViewModel.PreviewSeek(SeekSlider.Value);
        UpdateSeekTip();
    }

    private void OnSeekValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive || settingControls || !ViewModel.CanControl) return;
        ViewModel.PreviewSeek(e.NewValue);
        if (draggingSeek) UpdateSeekTip();
        else
        {
            // Slider may update its value before its handled PointerPressed event reaches us.
            // Yield to that event before treating a change as keyboard/UIA input.
            TrackCommand(CommitNonPointerSeekAsync(++seekEditVersion, ViewModel.DisplayPositionTicks, ViewModel.Snapshot.EntryGeneration));
        }
    }

    private async Task CommitNonPointerSeekAsync(int version, long ticks, long generation)
    {
        await Task.Yield();
        if (disposed || presentationFrozen || closing || transitionActive || draggingSeek || version != seekEditVersion) return;
        ViewModel.CommitSeekPreview();
        if (XamlRoot is not null && IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, SeekSlider))
            ShowKeyHint("跳转至 " + PlayerViewModel.FormatTicks(ticks));
        await RunAsync(() => session.SeekAsync(TimeSpan.FromTicks(ticks), generation, lifetime.Token), cancelSeekOnError: true);
    }

    private void OnSeekReleased(object sender, PointerRoutedEventArgs e) => CommitSeek();
    private void OnSeekCaptureLost(object sender, PointerRoutedEventArgs e) => CommitSeek();

    private void CommitSeek()
    {
        if (disposed || presentationFrozen || closing || transitionActive || !draggingSeek) return;
        seekEditVersion++;
        draggingSeek = false;
        pointerPressed = false;
        if (!seekPointerInside) HideSeekTip();
        ViewModel.CommitSeekPreview();
        var target = TimeSpan.FromTicks(ViewModel.DisplayPositionTicks);
        Run(() => session.SeekAsync(target, ViewModel.Snapshot.EntryGeneration, lifetime.Token), cancelSeekOnError: true);
        if (seekPointerInside) UpdateSeekTip();
    }

    private void OnSeekPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(SeekHost).Position;
        if (point.X < 0 || point.X > SeekHost.ActualWidth || point.Y < 0 || point.Y > SeekHost.ActualHeight)
        {
            ExitSeekHover();
            return;
        }
        PreviewSeekHover((point.X - SeekInset) / Math.Max(1, SeekTrackWidth));
    }

    private void OnSeekPointerExited(object sender, PointerRoutedEventArgs e) => ExitSeekHover();

    private void PreviewSeekHover(double fraction)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanControl) return;
        seekPointerInside = true;
        seekHoverFraction = Math.Clamp(fraction, 0, 1);
        if (!draggingSeek) UpdateSeekTip();
    }

    private void ExitSeekHover()
    {
        if (disposed || presentationFrozen) return;
        seekPointerInside = false;
        if (!draggingSeek) HideSeekTip();
    }

    private void UpdateSeekTip()
    {
        if (disposed || presentationFrozen) return;
        if (!SeekTipVisible)
        {
            SeekTip.Visibility = Visibility.Visible;
            if (ViewModel.ShowUpNext || ViewModel.ShowSkipIntro) UpdateStatus();
        }
        seekTipSeconds = draggingSeek ? SeekSlider.Value : seekHoverFraction * SeekSlider.Maximum;
        var ticks = ViewModel.ClampPosition((long)(seekTipSeconds * TimeSpan.TicksPerSecond));
        if (ticks / TimeSpan.TicksPerSecond != seekTipSecond)
        {
            seekTipSecond = ticks / TimeSpan.TicksPerSecond;
            SeekTipText.Text = PlayerViewModel.FormatTicks(ticks);
        }
        if (window.IsPictureInPicture) SeekChapterText.Visibility = Visibility.Collapsed;
        else SelectSeekFrame(ticks);
        PositionSeekTip();
    }

    private void OnSeekHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (disposed || presentationFrozen) return;
        DrawBuffers();
        RefreshSeekTimeline();
    }

    private void DrawBuffers()
    {
        if (disposed || presentationFrozen) return;
        var duration = ViewModel.Snapshot.DurationTicks;
        var width = SeekTrackWidth;
        var used = 0;
        if (duration > 0 && width > 0)
        {
            foreach (var range in ViewModel.Snapshot.BufferedRanges)
            {
                var left = SeekInset + Math.Clamp((double)range.StartTicks / duration, 0, 1) * width;
                var right = SeekInset + Math.Clamp((double)range.EndTicks / duration, 0, 1) * width;
                if (right <= left) continue;
                Border bar;
                if (used < BufferedCanvas.Children.Count) bar = BufferedCanvas.Children[used].As<Border>();
                else
                {
                    bar = XamlResources.Border(XamlResources.Template(Resources, "BufferedRangeTemplate"));
                    BufferedCanvas.Children.Add(bar);
                }
                bar.Width = right - left;
                Canvas.SetLeft(bar, left);
                used++;
            }
        }
        while (BufferedCanvas.Children.Count > used) BufferedCanvas.Children.RemoveAt(BufferedCanvas.Children.Count - 1);
    }

    private void OnVolumeEntered(object sender, PointerRoutedEventArgs e)
        => SetVolumePointerInside(ReferenceEquals(sender, VolumePopup), true);
    private void OnVolumeExited(object sender, PointerRoutedEventArgs e)
        => SetVolumePointerInside(ReferenceEquals(sender, VolumePopup), false);

    internal void SetVolumePointerInside(bool popup, bool inside)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        if (popup) volumePopupPointerInside = inside;
        else volumePointerInside = inside;
        if (inside)
        {
            SetVolumeOpen(true);
            Activity();
        }
        else
        {
            // 按钮和覆盖层是兄弟节点；等本次指针路由完成再判断，避免跨入滑块时闪退。
            DispatcherQueue.TryEnqueue(HideVolumeIfIdle);
        }
    }

    private void OnVolumeGotFocus(object sender, RoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        SetVolumeOpen(true);
        Activity();
    }

    private void OnVolumeLostFocus(object sender, RoutedEventArgs e)
    {
        if (disposed || presentationFrozen) return;
        // 焦点先离开静音按钮再进入滑块；等焦点路由完成后决定是否收起。
        DispatcherQueue.TryEnqueue(HideVolumeIfIdle);
    }

    private void HideVolumeIfIdle()
    {
        if (disposed || presentationFrozen || volumePointerInside || volumePopupPointerInside || dragVolume || pointerPressed) return;
        var focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (IsWithin(focused, VolumeHost) || IsWithin(focused, VolumePopup)) return;
        SetVolumeOpen(false);
    }

    private void SetVolumeOpen(bool open)
    {
        if (open && (HasOpenMenu || window.IsPictureInPicture)) return;
        var wasOpen = VolumePopup.Visibility == Visibility.Visible;
        VolumePopup.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            MuteButton.Background = XamlResources.Brush(Application.Current.Resources, "PlayerHoverBrush");
            PositionVolumePopup();
            if (!wasOpen) AnimateVolumeCard(CanAnimate);
        }
        else
        {
            MuteButton.ClearValue(Button.BackgroundProperty);
            var visual = ElementCompositionPreview.GetElementVisual(VolumeCardHost);
            visual.StopAnimation("Opacity");
            visual.Properties.StopAnimation("Translation");
        }
    }

    private void AnimateVolumeCard(bool animate)
    {
        var visual = ElementCompositionPreview.GetElementVisual(VolumeCardHost);
        visual.StopAnimation("Opacity");
        visual.Properties.StopAnimation("Translation");
        if (!animate)
        {
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }
        visual.Opacity = 0f;
        visual.Properties.InsertVector3("Translation", new Vector3(0, 6f, 0));
        var compositor = visual.Compositor;
        using var ease = Motion.CreateEasing(compositor, Motion.EaseOut);
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = Motion.Feedback;
        fade.InsertKeyFrame(1f, 1f, ease);
        using var rise = compositor.CreateVector3KeyFrameAnimation();
        rise.Duration = Motion.Feedback;
        rise.InsertKeyFrame(1f, Vector3.Zero, ease);
        visual.StartAnimation("Opacity", fade);
        visual.Properties.StartAnimation("Translation", rise);
    }

    private void CloseVolume()
    {
        volumePointerInside = volumePopupPointerInside = dragVolume = false;
        if (XamlRoot is not null && IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, VolumePopup))
            Focus(FocusState.Programmatic);
        SetVolumeOpen(false);
    }

    private void OnVolumeLayoutChanged(object sender, SizeChangedEventArgs e)
    {
        if (!disposed && !presentationFrozen && VolumePopup is not null && VolumePopup.Visibility == Visibility.Visible)
            PositionVolumePopup();
        if (HasOpenMenu) PositionMenu();
    }

    private void PositionVolumePopup()
    {
        var anchor = VolumeHost.TransformToVisual(VolumeCanvas).TransformPoint(new(0, 0));
        Canvas.SetLeft(VolumePopup, anchor.X + (VolumeHost.ActualWidth - VolumePopup.Width) / 2);
        Canvas.SetTop(VolumePopup, Math.Max(0, anchor.Y - VolumePopup.Height));
    }

    private void OnVolumeDragEnded(object sender, PointerRoutedEventArgs e)
    {
        dragVolume = false;
        UpdateControls();
        DispatcherQueue.TryEnqueue(HideVolumeIfIdle);
    }

    private void OnAnyPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (surfacePointer is null) pointerPressed = false;
        else if (surfacePointer.PointerId == e.Pointer.PointerId) EndSurfacePress();
        DispatcherQueue.TryEnqueue(HideVolumeIfIdle);
    }

    private void OnVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive || settingControls || !ViewModel.CanControl) return;
        if (!dragVolume && XamlRoot is not null && IsWithin(FocusManager.GetFocusedElement(XamlRoot) as DependencyObject, VolumeSlider))
            ShowKeyHint("音量 " + e.NewValue.ToString("0", CultureInfo.InvariantCulture) + "%");
        Run(() => session.SetVolumeAsync(e.NewValue, lifetime.Token));
    }

    private void OnPauseClick(object sender, RoutedEventArgs e) => Run(() => session.TogglePauseAsync(lifetime.Token));
    private void OnMuteClick(object sender, RoutedEventArgs e) => Run(() => session.SetMutedAsync(!ViewModel.Snapshot.IsMuted, lifetime.Token));
    private void OnPreviousClick(object sender, RoutedEventArgs e) => NavigateEpisode(next: false);
    private void OnNextClick(object sender, RoutedEventArgs e) => NavigateEpisode(next: true);

    private void NavigateEpisode(bool next)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !(next ? ViewModel.CanNext : ViewModel.CanPrevious)) return;
        var generation = ViewModel.Snapshot.EntryGeneration;
        Run(() => next ? session.NextAsync(generation, lifetime.Token) : session.PreviousAsync(generation, lifetime.Token));
    }

    private void OnRetryClick(object sender, RoutedEventArgs e) => Retry();
    private void Retry() => Run(() => session.RetryAsync(lifetime.Token));

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (!transitionActive) _ = CloseAsync();
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e)
    {
        if (!disposed && !presentationFrozen && !closing && !transitionActive) window.ToggleFullscreen();
    }

    internal bool CanEnterPictureInPicture => !disposed && !presentationFrozen && !closing && !transitionActive &&
        !ViewModel.IsExternal && !ViewModel.IsFailed;

    private void OnPictureInPictureClick(object sender, RoutedEventArgs e)
    {
        if (CanEnterPictureInPicture) window.TogglePictureInPicture();
    }

    private void OnDismissUpNextClick(object sender, RoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.ShowUpNext) return;
        var generation = ViewModel.Snapshot.EntryGeneration;
        Run(() => session.CancelAutoAdvanceAsync(generation, lifetime.Token));
    }

    private void OnSkipIntroClick(object sender, RoutedEventArgs e)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.ShowSkipIntro) return;
        var current = session.Snapshot;
        if (current.EntryGeneration != ViewModel.Snapshot.EntryGeneration || current.IsSeeking ||
            current.Timeline.IntroEndAt(current.PositionTicks, current.DurationTicks) is not { } end) return;
        Run(() => session.SeekAsync(TimeSpan.FromTicks(end), current.EntryGeneration, lifetime.Token));
    }

    private void OnBulletChatChanged(object? sender, EventArgs e) => UpdateBulletChat();

    private void OnBulletChatSettingsChanged(object? sender, EventArgs e)
    {
        if (disposed || presentationFrozen) return;
        BulletChatView.Apply(settings.Current.BulletChat);
        UpdateBulletChat();
    }

    // 拖动滑块时先直接作用到画面，稍后才落盘。
    private void OnBulletChatPreview(object? sender, BulletChatSettings preview)
    {
        if (!disposed && !presentationFrozen) BulletChatView.Apply(preview);
    }

    private void OnBulletChatPanelCompleted(object? sender, EventArgs e)
    {
        if (ReferenceEquals(openMenuContent, BulletChatPanel)) HideMenus();
    }

    private bool CanShowBulletChat => attached && !transitionActive && !closing && !window.IsPictureInPicture;

    private void UpdateBulletChat()
    {
        if (disposed || presentationFrozen) return;
        var state = bulletChat.Current;
        var snapshot = ViewModel.Snapshot;
        // 只显示属于当前条目的弹幕：切集后，上一集的结果在新结果到达前不上屏。
        var current = state.Status == BulletChatStatus.Loaded && state.ItemId == snapshot.Entry?.ItemId;
        BulletChatView.SetComments(current ? state.Comments : []);
        BulletChatView.Sync(snapshot, CanShowBulletChat);
        BulletChatGlyph.Opacity = settings.Current.BulletChat.Enabled ? 1 : .45;
    }

    private void ToggleBulletChat()
    {
        var enabled = !settings.Current.BulletChat.Enabled;
        ShowKeyHint(enabled ? "弹幕 开" : "弹幕 关");
        Run(() => settings.UpdateAsync(value => value with { BulletChat = value.BulletChat with { Enabled = enabled } }, lifetime.Token));
    }

    private void RefreshRateMenu()
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        var current = ViewModel.Snapshot.PlaybackRate;
        RatePanel.SetGroups([new("倍速", [.. Rates.Select(rate => new PlayerChoice(
            rate == 1 ? "正常" : rate.ToString("0.##", CultureInfo.InvariantCulture) + "×", Math.Abs(current - rate) < .001, () => SelectRate(rate)))])]);
    }

    private void RefreshSubtitlesMenu()
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        var snapshot = ViewModel.Snapshot;
        var embedded = snapshot.EngineKind == EngineKind.Embedded;
        List<PlayerChoiceGroup> groups =
        [
            new(embedded ? "主字幕" : "字幕", [new(embedded ? "关闭主字幕" : "关闭字幕", snapshot.SelectedSubtitleTrackId is null,
                () => SelectTrack(null, subtitle: true, snapshot.EntryGeneration)),
                .. snapshot.SubtitleTracks.Take(32).Select(track => TrackChoice(track, subtitle: true, snapshot))]),
        ];
        if (embedded)
        {
            var generation = snapshot.EntryGeneration;
            void Choose(string? id) => Run(() => session.SelectSecondarySubtitleAsync(id, generation, lifetime.Token));
            var selected = snapshot.SecondarySubtitle?.TrackId;
            var choices = snapshot.SubtitleTracks
                .Where(track => track.CanBeSecondarySubtitle && track.Id != snapshot.SelectedSubtitleTrackId)
                .Select(track => new PlayerChoice(track.Label, track.Id == selected, () => Choose(track.Id))).ToList();
            if (choices.Count > 0 || selected is not null)
                choices.Insert(0, new("关闭副字幕", selected is null, () => Choose(null)));
            groups.Add(new("副字幕 · 仅本集", choices, "没有其他可用的 SRT 或 VTT 文本字幕"));
        }
        SubtitlesPanel.SetGroups(groups);
    }

    private void RefreshAudioMenu()
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        var snapshot = ViewModel.Snapshot;
        AudioPanel.SetGroups([new("音轨", [.. snapshot.AudioTracks.Take(32).Select(track => TrackChoice(track, subtitle: false, snapshot))], "没有可选音轨")]);
    }

    private PlayerChoice TrackChoice(TrackInfo track, bool subtitle, SessionSnapshot snapshot) => new(
        track.Label.Length > 96 ? track.Label[..96] : track.Label,
        (subtitle ? snapshot.SelectedSubtitleTrackId : snapshot.SelectedAudioTrackId) == track.Id,
        () => SelectTrack(track.Id, subtitle, snapshot.EntryGeneration));

    private void RefreshVideoQualityMenu()
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanChangeVideoQuality) return;
        var current = ViewModel.VideoQualityMode;
        VideoQualityPanel.SetGroups([new("模式",
        [
            new("标准", current == VideoQualityMode.Standard, () => SelectVideoQuality(VideoQualityMode.Standard)),
            new("清晰", current == VideoQualityMode.Clear, () => SelectVideoQuality(VideoQualityMode.Clear)),
            new("动画", current == VideoQualityMode.Anime, () => SelectVideoQuality(VideoQualityMode.Anime)),
        ])]);
    }

    private void SelectVideoQuality(VideoQualityMode mode)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !ViewModel.CanChangeVideoQuality) return;
        HideMenus();
        Run(async () =>
        {
            ViewModel.IsVideoQualityCommandPending = true;
            try { await session.SetVideoQualityModeAsync(mode, lifetime.Token); }
            finally
            {
                if (!disposed && !presentationFrozen) ViewModel.IsVideoQualityCommandPending = false;
            }
        });
    }

    private void SelectRate(double rate)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        HideMenus();
        Run(() => session.SetRateAsync(rate, lifetime.Token));
    }

    private void SelectTrack(string? trackId, bool subtitle, long? expectedGeneration = null)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        var generation = expectedGeneration ?? ViewModel.Snapshot.EntryGeneration;
        Run(() => subtitle ? session.SelectSubtitleTrackAsync(trackId, generation, lifetime.Token) : session.SelectAudioTrackAsync(trackId, generation, lifetime.Token));
    }

    private void Run(Func<Task> action, bool cancelSeekOnError = false) => TrackCommand(RunAsync(action, cancelSeekOnError));

    private async Task RunAsync(Func<Task> action, bool cancelSeekOnError)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        try { await action(); }
        catch (OperationCanceledException)
        {
            if (cancelSeekOnError && !disposed && !presentationFrozen) ViewModel.CancelSeekPreview();
        }
        catch (AppException ex)
        {
            if (disposed || presentationFrozen) return;
            if (cancelSeekOnError) ViewModel.CancelSeekPreview();
            toasts.Show(ToastKind.Error, ex.Error.Message);
        }
    }
}
