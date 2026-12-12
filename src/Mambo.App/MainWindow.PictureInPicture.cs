using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace Mambo.App;

public sealed partial class MainWindow
{
    // 只改变原窗口的呈现方式。保留同一个 HWND、XamlRoot、VideoSurface 和 libmpv 交换链。
    private sealed record RestoreState(RectInt32 Bounds, bool Maximized, bool Fullscreen, bool AlwaysOnTop, bool Maximizable);

    private RestoreState? pictureInPicture;
    private bool changingPresentation;
    private RectInt32 CurrentBounds => new(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);

    private void SetPictureInPicture(bool enabled)
    {
        if (changingPresentation || isClosed) return;
        if (enabled) EnterPictureInPicture();
        else if (pictureInPicture is { } state) LeavePictureInPicture(state.Fullscreen);
    }

    private void EnterPictureInPicture(RectInt32? previousBounds = null)
    {
        if (closing || pictureInPicture is not null || shell.ActivePlayer is not { CanEnterPictureInPicture: true }) return;
        var fullscreen = context.IsFullscreen;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var scale = Scale;
        var inset = (int)Math.Round(24 * scale);
        var width = (int)Math.Round(480 * scale);
        var height = (int)Math.Round(270 * scale);
        var target = previousBounds ?? new RectInt32(area.X + area.Width - width - inset, area.Y + area.Height - height - inset, width, height);
        changingPresentation = true;
        try
        {
            if (fullscreen) AppWindow.SetPresenter(presenter);
            var maximized = presenter.State == OverlappedPresenterState.Maximized;
            pictureInPicture = new RestoreState(maximized || fullscreen ? normalBounds : CurrentBounds,
                maximized, fullscreen, presenter.IsAlwaysOnTop, presenter.IsMaximizable);
            if (presenter.State != OverlappedPresenterState.Restored) presenter.Restore();
            presenter.IsMaximizable = false;
            presenter.IsAlwaysOnTop = true;
            ApplyMinimumSize();
            AppWindow.MoveAndResize(KeepVisible(target));
        }
        finally { changingPresentation = false; }
        UpdatePresentation();
        chrome.UpdateRegions();
    }

    private void LeavePictureInPicture(bool fullscreen)
    {
        if (pictureInPicture is not { } state) return;
        changingPresentation = true;
        try
        {
            if (presenter.State != OverlappedPresenterState.Restored) presenter.Restore();
            presenter.IsAlwaysOnTop = state.AlwaysOnTop;
            presenter.IsMaximizable = state.Maximizable;
            // 先移动到原显示器，再按目标 DPI 恢复最小尺寸，避免沿用小窗所在屏幕的缩放。
            AppWindow.MoveAndResize(KeepVisible(state.Bounds));
            pictureInPicture = null;
            ApplyMinimumSize();
            normalBounds = CurrentBounds;
            if (state.Maximized) presenter.Maximize();
            if (fullscreen) AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }
        finally { changingPresentation = false; }
        UpdatePresentation();
        chrome.UpdateRegions();
    }

    private static RectInt32 KeepVisible(RectInt32 bounds)
    {
        // 原显示器可能已拔出。正常情况下保留用户原来的跨屏位置与尺寸。
        if (DisplayArea.GetFromRect(bounds, DisplayAreaFallback.None) is { } display &&
            bounds.Y >= display.WorkArea.Y && bounds.Y < display.WorkArea.Y + display.WorkArea.Height - 40)
            return bounds;
        var area = DisplayArea.GetFromRect(bounds, DisplayAreaFallback.Nearest).WorkArea;
        var width = Math.Min(bounds.Width, area.Width);
        var height = Math.Min(bounds.Height, area.Height);
        return new RectInt32(Math.Clamp(bounds.X, area.X, area.X + area.Width - width),
            Math.Clamp(bounds.Y, area.Y, area.Y + area.Height - height), width, height);
    }
}
