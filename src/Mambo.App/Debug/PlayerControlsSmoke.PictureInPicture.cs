using Mambo.App.Shell;
using Mambo.App.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using Windows.System;
using WinRT;

namespace Mambo.App.Debug;

internal static partial class PlayerControlsSmoke
{
    private static async Task ProbePictureInPictureAsync(MainWindow window, PlayerOverlay player, WindowContext context,
        PlayerControlsReport report, string shotDirectory, CancellationToken token)
    {
        report.Stage = "PictureInPicture";
        var app = window.AppWindow;
        var presenter = app.Presenter.As<OverlappedPresenter>();
        var size = app.Size;
        var position = app.Position;
        var generation = player.Session.Snapshot.EntryGeneration;
        var surface = player.VideoSurface;
        var title = window.Shell.TitleBarElement;
        var button = player.FindName("PictureInPictureButton").As<Button>();
        var mute = player.FindName("MuteButton").As<Button>();
        var comments = player.FindName("BulletChatView").As<FrameworkElement>();
        bool Normal() => !context.IsImmersive && !presenter.IsAlwaysOnTop && presenter.IsMaximizable &&
            title.Visibility == Visibility.Visible && app.Size == size && app.Position == position;
        bool SamePlayer() => window.Shell.ActivePlayer == player && player.VideoSurface == surface &&
            player.Session.Snapshot.EntryGeneration == generation;

        await InvokeButtonAsync(player, "进入画中画", token);
        await CheckAsync(report, "CompactTopmostResizable", () => context.IsPictureInPicture && !context.IsFullscreen &&
            presenter.IsAlwaysOnTop && presenter.IsResizable && !presenter.IsMaximizable && app.Size.Width < size.Width &&
            title.Visibility == Visibility.Collapsed && !player.EpisodePanelVisible && player.ActualWidth < 550, token);
        Mark(report, "CompactKeepsSurfaceAndSession", SamePlayer());
        Mark(report, "CompactSuspendsCommentsWithoutChangingPreference", comments.Visibility == Visibility.Collapsed &&
            !await player.DispatchSmokeKeyAsync(VirtualKey.D));
        Mark(report, "CompactHidesMenusAndEpisodeShortcut", player.FindName("AudioButton").As<Button>().Visibility == Visibility.Collapsed &&
            player.FindName("ShortcutsButton").As<Button>().Visibility == Visibility.Collapsed &&
            !await player.DispatchSmokeKeyAsync(VirtualKey.F1) && !player.HasOpenMenu &&
            !await player.DispatchSmokeKeyAsync(VirtualKey.E));
        Mark(report, "CompactMuteHasNoFloatingSlider", mute.Focus(FocusState.Keyboard) &&
            player.FindName("VolumePopup").As<Border>().Visibility == Visibility.Collapsed && !player.HandleVolumeTab(false));
        var scale = player.XamlRoot.RasterizationScale;
        var small = new SizeInt32((int)Math.Round(320 * scale), (int)Math.Round(180 * scale));
        app.Resize(small);
        await CheckAsync(report, "CompactMinimumFitsTransport", () => player.ActualWidth is > 260 and <= 321 &&
            button.ActualWidth > 0 && button.TransformToVisual(player).TransformPoint(new(0, 0)).X >
                player.FindName("NextButton").As<Button>().TransformToVisual(player).TransformPoint(new(34, 0)).X, token);
        await UiLabSmoke.ShotAsync(window, shotDirectory, "picture-in-picture", new UiLabReport(), token);
        await player.DispatchSmokeKeyAsync(VirtualKey.Escape);
        await CheckAsync(report, "CompactEscapeRestoresWindow", () => Normal() && SamePlayer() && player.EpisodePanelVisible, token);
        // 只有返回仍在播放的窗口才应重新显示弹幕层。停止播放会释放整个播放层。
        Mark(report, "CompactRestoresCommentsOnReturn", comments.Visibility == Visibility.Visible);

        await InvokeButtonAsync(window.Shell, "最大化或还原", token);
        await CheckAsync(report, "TitleBarMaximizesWindow", () => context.IsMaximized, token);
        await InvokeButtonAsync(player, "进入画中画", token);
        await WaitAsync(() => context.IsPictureInPicture, token);
        await InvokeButtonAsync(player, "退出画中画", token);
        await CheckAsync(report, "CompactRestoresMaximized", () => !context.IsImmersive && context.IsMaximized &&
            !presenter.IsAlwaysOnTop && SamePlayer(), token);
        await InvokeButtonAsync(window.Shell, "最大化或还原", token);
        await CheckAsync(report, "CompactRestoresNormalBoundsAfterMaximize", Normal, token);

        await player.DispatchSmokeKeyAsync(VirtualKey.F11);
        await WaitAsync(() => context.IsFullscreen, token);
        await InvokeButtonAsync(player, "进入画中画", token);
        await WaitAsync(() => context.IsPictureInPicture, token);
        await player.DispatchSmokeKeyAsync(VirtualKey.Escape);
        await CheckAsync(report, "CompactRestoresFullscreen", () => context.IsFullscreen && !context.IsPictureInPicture && SamePlayer(), token);
        await player.DispatchSmokeKeyAsync(VirtualKey.F11);
        await CheckAsync(report, "CompactReleaseFullscreenWindow", () => !context.IsImmersive && !presenter.IsAlwaysOnTop &&
            presenter.IsMaximizable && title.Visibility == Visibility.Visible, token);
        await CheckAsync(report, "CompactReleaseFullscreenSize", () => app.Size == size, token);
        await CheckAsync(report, "CompactReleaseFullscreenPosition", () => app.Position == position, token);
        await InvokeButtonAsync(player, "进入画中画", token);
        await CheckAsync(report, "CompactEnterBeforeF11", () => context.IsPictureInPicture, token);
        await player.DispatchSmokeKeyAsync(VirtualKey.F11);
        await CheckAsync(report, "CompactF11GoesFullscreen", () => context.IsFullscreen && !context.IsPictureInPicture && SamePlayer(), token);
        await InvokeButtonAsync(player, "进入画中画", token);
        await WaitAsync(() => context.IsPictureInPicture, token);
        await InvokeButtonAsync(player, "关闭播放", token);
        await CheckAsync(report, "CompactStopRestoresBrowsing", () => Normal() && window.Shell.ActivePlayer is null &&
            !window.Shell.IsTransitioning, token);
        await CheckAsync(report, "CompactRestoresCustomTitleBarRegions", () => HasCustomTitleBar(window), token);
    }
}
