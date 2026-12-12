#if MAMBO_DIAGNOSTICS
using Mambo.Core.Contracts;
using VirtualKey = Windows.System.VirtualKey;

namespace Mambo.App.Views;

public sealed partial class PlayerOverlay
{
    private Task lastCommand = Task.CompletedTask;

    internal bool ControlsVisible => chromeVisible;
    internal Microsoft.UI.Xaml.FrameworkElement VideoViewportElement => VideoHost;
    internal string KeyHintText => KeyHintLabel.Text;
    internal double SeekTipSeconds => seekTipSeconds;
    internal bool EpisodeGridVisible => EpisodeGridLayout.Visibility == Microsoft.UI.Xaml.Visibility.Visible &&
        EpisodeGridScroll.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
    internal bool ErrorPanelVisible => ErrorPanel.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
    internal bool OpeningPanelVisible => OpeningPanel.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
    internal bool SlowOpeningVisible => OpeningPanelVisible && SlowOpeningHint.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
    internal bool BufferingVisible => BufferingPill.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
    internal double DisplayedSeekSeconds => SeekSlider.Value;
    internal bool IsPresentationFrozen => presentationFrozen;
    internal bool HasAttachedSurface => attached;
    internal bool HasVideoSurface => VideoHost.Children.Contains(Surface);
    internal Mambo.App.BulletChat.BulletChatLayer BulletChatLayer => BulletChatView;
    internal BulletChatPanel BulletChatPanelView => BulletChatPanel;
    internal bool BulletChatButtonDimmed => BulletChatGlyph.Opacity < 1;
    internal bool IsClockRunning => clock.IsRunning;
    internal bool IsSingleClickPending => singleClick.IsRunning;
    internal static int RateChoiceCount => Rates.Length;
    internal bool StateAnimationsRunning => openingAnimationRunning || bufferingAnimationRunning;

    internal void ShowBulletChatPanelForSmoke() => ShowMenu(BulletChatButton);

    internal void ShowControlsForSmoke()
    {
        if (disposed || presentationFrozen || closing) return;
        pointerInside = true;
        Activity();
    }

    /// <summary>回归入口复用真实事件的分派路径；调用后还需等待快照通知到达。</summary>
    internal async Task<bool> DispatchSmokeKeyAsync(VirtualKey key, bool alt = false, bool control = false, bool wasKeyDown = false)
    {
        var handled = HandleKey(key, alt, control, wasKeyDown);
        if (handled) await lastCommand;
        return handled;
    }

    internal void DispatchSmokeTap(bool doubleTap = false)
    {
        if (doubleTap) HandleSurfaceDoubleTap();
        else HandleSurfaceTap();
    }

    internal PlayerChoicePanel ShowMenuForSmoke(bool tracks)
    {
        ShowMenu(tracks ? SubtitlesButton : RateButton);
        return tracks ? SubtitlesPanel : RatePanel;
    }

    internal PlayerChoicePanel ShowAudioMenuForSmoke()
    {
        ShowMenu(AudioButton);
        return AudioPanel;
    }

    internal PlayerChoicePanel ShowVideoQualityMenuForSmoke()
    {
        ShowMenu(VideoQualityButton);
        return VideoQualityPanel;
    }

    internal async Task DispatchSmokeVideoQualityAsync(VideoQualityMode mode)
    {
        SelectVideoQuality(mode);
        await lastCommand;
    }

    internal void ToggleEpisodesForSmoke() => ToggleEpisodePanel(animate: false);
    internal void DispatchSmokeSeekHover(double fraction) => PreviewSeekHover(fraction);
    internal void DispatchSmokeSeekExit() => ExitSeekHover();
    internal void SetEpisodeGridForSmoke(bool grid) => SetEpisodeLayout(grid);

    internal async Task SetEpisodeGridForSmokeAsync(bool grid)
    {
        SetEpisodeLayout(grid);
        await Task.WhenAll(layoutSave, episodeGridTransition.PendingTransition, episodeListTransition.PendingTransition);
    }

    internal async Task DispatchSmokeEpisodeAsync(string itemId)
    {
        SelectEpisode(itemId);
        await lastCommand;
    }

    internal async Task DispatchSmokeRateAsync(double rate)
    {
        if (!Rates.Contains(rate)) throw new ArgumentOutOfRangeException(nameof(rate));
        SelectRate(rate);
        await lastCommand;
    }

    internal async Task DispatchSmokeTrackAsync(string? trackId, bool subtitle)
    {
        var tracks = subtitle ? ViewModel.Snapshot.SubtitleTracks : ViewModel.Snapshot.AudioTracks;
        if (!(subtitle && trackId is null) && !tracks.Any(track => track.Id == trackId)) throw new ArgumentException("菜单中没有该轨道。", nameof(trackId));
        SelectTrack(trackId, subtitle);
        await lastCommand;
    }

    internal async Task DispatchSmokeSeekAsync(double seconds)
    {
        BeginSmokeSeek(seconds);
        await CommitSmokeSeekAsync();
    }

    internal void BeginSmokeSeek(double seconds)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        BeginSeek();
        SeekSlider.Value = seconds;
    }

    internal async Task CommitSmokeSeekAsync()
    {
        CommitSeek();
        await lastCommand;
    }

    internal async Task DispatchSmokeRetryAsync()
    {
        Retry();
        await lastCommand;
    }

    internal async Task DispatchSmokeMouseButtonAsync(bool back)
    {
        HandleMouseButton(back);
        await lastCommand;
    }

    internal async Task DispatchSmokeNavigationAsync(bool next)
    {
        NavigateEpisode(next);
        await lastCommand;
    }

    internal async Task DispatchSmokeVolumeAsync(double volume)
    {
        if (disposed || presentationFrozen || closing || transitionActive) return;
        VolumeSlider.Value = Math.Clamp(volume, 0, 100);
        await lastCommand;
    }
}
#endif
