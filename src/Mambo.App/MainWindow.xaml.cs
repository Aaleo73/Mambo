using System.Runtime.InteropServices;
using Mambo.App.Composition;
using Mambo.App.Shell;
using Mambo.App.ViewModels;
using Mambo.App.Windowing;
using Mambo.App.Platform;
using Mambo.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace Mambo.App;

/// <summary>外壳窗口：无系统标题栏、亚克力背景、窗口位置记忆和有序退出。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "WinUI 窗口的 Closed 事件释放 chrome。")]
public sealed partial class MainWindow : Window
{
    private const int DefaultWidth = 1500;
    private const int DefaultHeight = 860;
    private const int MinimumWidth = 1100;
    private const int MinimumHeight = 720;
    private readonly ServiceProvider services;
    private readonly OverlappedPresenter presenter;
    private readonly ShellView shell;
    private readonly WindowChrome chrome;
    private readonly ThemeService theme;
    private readonly ISettingsService settings;
    private readonly WindowContext context;
    private readonly WindowResizeHook resizeHook;
    private readonly MamboBackdrop backdrop;
    private readonly PowerRequest power = new();
    private readonly SystemMediaControls mediaControls;
    private readonly nint hwnd;
    private RectInt32 normalBounds;
    private bool closing;
    private bool finalClose;
    private bool isClosed;
    private Task? closeRequest;

    public MainWindow(ServiceProvider services)
    {
        this.services = services;
        InitializeComponent();
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Program.MarkStartup("WindowCreated");
        WindowIcon.Apply(hwnd);
        theme = services.GetRequiredService<ThemeService>();
        settings = services.GetRequiredService<ISettingsService>();
        context = services.GetRequiredService<WindowContext>();
        context.WindowId = AppWindow.Id;
        context.Handle = hwnd;
        context.FullscreenRequested = SetFullscreen;
        context.PictureInPictureRequested = SetPictureInPicture;
        context.MaximizeRequested = ToggleMaximize;
        context.PlaybackActiveRequested = power.SetPlaying;
        context.UpdateCloseRequested = () => RequestCloseAsync(forUpdate: true);
        Activated += (_, e) => context.SetActive(e.WindowActivationState != WindowActivationState.Deactivated);
        services.GetRequiredService<ToastService>().Attach(DispatcherQueue);
        // XAML 模板里的图片和卡片经静态入口取得这两个服务，先创建它们。
        _ = services.GetRequiredService<Images.ImageLoader>();
        _ = services.GetRequiredService<CardActions>();

        // 先订阅会话变化，让后台恢复与窗口配置并行。无凭据时也不会漏掉登录引导通知。
        var shellViewModel = services.GetRequiredService<ShellViewModel>();
        Program.MarkStartup("BeforeSession");
        StartSession();

        var pages = services.GetRequiredService<PageFactory>();
        var playback = services.GetRequiredService<IPlaybackService>();
        mediaControls = new(playback, services.GetRequiredService<IUiScheduler>(),
            onButton => new WindowsMediaSession(hwnd, onButton));
        Program.MarkStartup("BeforeShell");
        shell = new ShellView(shellViewModel, services.GetRequiredService<Navigator>(),
            services.GetRequiredService<ToastService>(), services.GetRequiredService<DialogService>(), pages.Create,
            playback, context, services.GetRequiredService<BrowseTransitionCoordinator>(), services.GetRequiredService<ISettingsService>(),
            services.GetRequiredService<IBulletChatService>(), services.GetRequiredService<AppShutdownCoordinator>().ReportPageFailure);
        Program.MarkStartup("ShellCreated");
        Content = shell;
        Program.MarkStartup("ContentAttached");
        services.GetRequiredService<TitleBarService>().Attach(shell.SetCenterContent);
        Program.MarkStartup("BeforeBackdrop");
        backdrop = new MamboBackdrop();
        backdrop.AvailabilityChanged += OnBackdropAvailabilityChanged;
        SystemBackdrop = backdrop;

        // SetPresenter 可能等待 XAML 初始化。先挂接外壳和背景，在注册非客户区和恢复窗口位置前应用自绘标题栏。
        Program.MarkStartup("BeforeCustomFrame");
        presenter = OverlappedPresenter.Create();
        Program.MarkStartup("PresenterCreated");
        presenter.SetBorderAndTitleBar(true, false);
        Program.MarkStartup("PresenterConfigured");
        AppWindow.SetPresenter(presenter);
        Program.MarkStartup("CustomFrameReady");

        chrome = new WindowChrome(this, presenter, shell, hwnd);
        resizeHook = new WindowResizeHook(hwnd, shell.SetLiveResize);
        Program.MarkStartup("ChromeAttached");
        shell.MinimizeRequested += (_, _) => presenter.Minimize();
        shell.CloseRequested += OnShellCloseRequested;
        shell.Loaded += (_, _) => { if (shell.XamlRoot is { } root) root.Changed += (_, _) => ApplyMinimumSize(); };

        ApplyTheme();
        theme.Changed += OnThemeChanged;
        RestorePlacement();
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        Program.Instance?.Attach(() => DispatcherQueue.TryEnqueue(ActivateExistingInstance));
    }

    private async void StartSession()
    {
        try { await services.GetRequiredService<ISessionService>().RestoreAsync(); }
        catch (AppException) { }
        catch (OperationCanceledException) { }
    }

    private double Scale => GetDpiForWindow(hwnd) / 96.0;

    private void ApplyTheme() => shell.RequestedTheme = theme.ElementTheme;
    private void OnThemeChanged(object? sender, EventArgs args) => ApplyTheme();
    private void OnBackdropAvailabilityChanged(bool available) => shell.SetSystemBackdropAvailable(available);

    private void SetFullscreen(bool enabled)
    {
        if (changingPresentation || isClosed) return;
        // F11 / 双击从小窗直接进全屏。停播时外壳显式请求普通窗口，不重入此前的全屏。
        if (pictureInPicture is not null)
        {
            LeavePictureInPicture(enabled);
            return;
        }
        if (context.IsFullscreen == enabled) return;
        changingPresentation = true;
        try
        {
            // 切换 presenter 可能同步触发多次 Changed。过渡尺寸不可覆盖最终应还原的普通窗口。
            if (enabled)
            {
                if (presenter.State == OverlappedPresenterState.Restored) normalBounds = CurrentBounds;
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            }
            else
            {
                AppWindow.SetPresenter(presenter);
                if (presenter.State == OverlappedPresenterState.Restored && CurrentBounds != normalBounds)
                    AppWindow.MoveAndResize(KeepVisible(normalBounds));
            }
        }
        finally { changingPresentation = false; }
        UpdatePresentation();
        chrome.UpdateRegions();
    }

    private void ToggleMaximize()
    {
        if (context.IsFullscreen) SetFullscreen(false);
        chrome.ToggleMaximize();
    }

    private void UpdatePresentation() => context.SetPresentation(
        AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen,
        presenter.State == OverlappedPresenterState.Maximized,
        pictureInPicture is not null);

    private void ApplyMinimumSize()
    {
        var scale = Scale;
        presenter.PreferredMinimumWidth = (int)Math.Round((pictureInPicture is null ? MinimumWidth : 320) * scale);
        presenter.PreferredMinimumHeight = (int)Math.Round((pictureInPicture is null ? MinimumHeight : 180) * scale);
    }

    private void RestorePlacement()
    {
        ApplyMinimumSize();
        var saved = settings.Current.Window;
        if (saved is not null && saved.Width > 0 && saved.Height > 0)
        {
            var rect = new RectInt32(saved.X, saved.Y, saved.Width, saved.Height);
            if (DisplayArea.GetFromRect(rect, DisplayAreaFallback.None) is not null)
            {
                AppWindow.MoveAndResize(rect);
                normalBounds = rect;
                if (saved.IsMaximized) presenter.Maximize();
                return;
            }
        }
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)Math.Round(DefaultWidth * Scale), area.Width);
        var height = Math.Min((int)Math.Round(DefaultHeight * Scale), area.Height);
        normalBounds = new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
        AppWindow.MoveAndResize(normalBounds);
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (changingPresentation) return;
        if (pictureInPicture is null && (args.DidPositionChange || args.DidSizeChange) &&
            AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped && presenter.State == OverlappedPresenterState.Restored)
            normalBounds = new RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
        if (args.DidPresenterChange || args.DidSizeChange) UpdatePresentation();
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (finalClose) return;
        args.Cancel = true;
        await RequestCloseAsync();
    }

    private async void OnShellCloseRequested(object? sender, EventArgs args) => await RequestCloseAsync();

    private Task RequestCloseAsync(bool forUpdate = false)
    {
        if (closing || isClosed) return closeRequest ?? Task.CompletedTask;
        closing = true;
#if MAMBO_DIAGNOSTICS
        CloseRequestCountForSmoke++;
#endif
        return closeRequest = CloseRequestedCoreAsync(forUpdate);
    }

    private async Task CloseRequestedCoreAsync(bool forUpdate)
    {
        MarkLifetime("WindowClosing");
        // 系统 Closing 与自绘按钮共用确认/清理；先返回原生回调，最终 Close 仍须排队。
        await Task.Yield();
        var playback = services.GetRequiredService<IPlaybackService>();
        // 还原外壳后承载退出确认框、保存布局。取消时仅恢复原会话的小窗。
        var compactSession = pictureInPicture is null ? null : playback.Current;
        var compactBounds = CurrentBounds;
        if (pictureInPicture is { } compact) LeavePictureInPicture(compact.Fullscreen);
        if (!forUpdate && playback.Current is not null &&
            !await services.GetRequiredService<DialogService>().ConfirmAsync(new ConfirmRequest("退出应用？", "正在播放。关闭应用会结束播放并保存进度，是否退出？", "退出", danger: true)))
        {
            closing = false;
            closeRequest = null;
            if (compactSession is not null && ReferenceEquals(compactSession, playback.Current))
                EnterPictureInPicture(compactBounds);
            return;
        }
        try
        {
            await ShutdownResourcesAsync(savePlacement: true);
#if MAMBO_DIAGNOSTICS
            // 只有本轮假 UI 诊断可延迟最终关窗写报告。
            var beforeClose = BeforeFinalCloseForSmoke;
            BeforeFinalCloseForSmoke = null;
            if (Program.Arguments.Contains("--ui-smoke", StringComparer.Ordinal) && beforeClose is not null)
                await beforeClose();
#endif
        }
        finally
        {
            finalClose = true;
            MarkLifetime("WindowCloseQueued");
            if (!DispatcherQueue.TryEnqueue(Close))
            {
                Environment.ExitCode = 1;
                Application.Current.Exit();
            }
        }
    }

    private async Task ShutdownResourcesAsync(bool savePlacement)
    {
        MarkLifetime("ShutdownStarted");
        mediaControls.Dispose();
        var lifecycle = services.GetRequiredService<AppShutdownCoordinator>();
        if (savePlacement)
        {
            var placement = new WindowPlacement(normalBounds.X, normalBounds.Y, normalBounds.Width, normalBounds.Height,
                presenter.State == OverlappedPresenterState.Maximized);
            await RunStepAsync("保存窗口位置", "PlacementSaved", () => settings.UpdateAsync(s => s with { Window = placement }));
        }
        // 一步失败仍要继续停播、卸载页面并释放容器，不能再向即将释放的通知栏发消息。
        await RunStepAsync("保存播放偏好", "PreferencesSaved", shell.FlushPlaybackPreferencesAsync);
        await RunStepAsync("关闭播放与保存状态", "BackendClosed", lifecycle.CloseAsync);
        await RunStepAsync("卸载外壳", "ShellDisposed", () => { shell.Dispose(); return Task.CompletedTask; });
        await RunStepAsync("释放应用服务", "ServicesDisposed", () => services.DisposeAsync().AsTask());
#if MAMBO_DIAGNOSTICS
        HasCompletedShutdownForSmoke = true;
        ShutdownFailureForSmoke = lifecycle.ShutdownFailure;
        if (ShutdownFailureForSmoke is { } failure) Debug.LifetimeProbe.Record(failure);
#endif

        async Task RunStepAsync(string stage, string completed, Func<Task> action)
        {
            try { await action(); MarkLifetime(completed); }
            catch (Exception error) { lifecycle.RecordShutdownFailure(stage, error); }
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        MarkLifetime("WindowClosed");
        isClosed = true;
        mediaControls.Dispose();
        backdrop.AvailabilityChanged -= OnBackdropAvailabilityChanged;
        shell.CloseRequested -= OnShellCloseRequested;
        theme.Changed -= OnThemeChanged;
        AppWindow.Changed -= OnAppWindowChanged;
        AppWindow.Closing -= OnClosing;
        context.FullscreenRequested = null;
        context.PictureInPictureRequested = null;
        context.MaximizeRequested = null;
        context.PlaybackActiveRequested = null;
        context.UpdateCloseRequested = null;
        resizeHook.Dispose(); chrome.Dispose(); power.Dispose();
        MarkLifetime("WindowHooksDisposed");
    }

    private void ActivateExistingInstance()
    {
        if (closing || isClosed) return;
        if (!context.IsFullscreen && presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
        Activate();
        _ = SetForegroundWindow(hwnd);
    }

    [System.Diagnostics.Conditional("MAMBO_DIAGNOSTICS")]
    private static void MarkLifetime(string stage)
    {
#if MAMBO_DIAGNOSTICS
        Debug.LifetimeProbe.Mark(stage);
#endif
    }

    internal ShellView Shell => shell;
    internal ServiceProvider Services => services;
#if MAMBO_DIAGNOSTICS
    internal bool IsCloseRequestPendingForSmoke => closing && !finalClose && !isClosed;
    internal bool HasCompletedShutdownForSmoke { get; private set; }
    internal Exception? ShutdownFailureForSmoke { get; private set; }
    internal int CloseRequestCountForSmoke { get; private set; }
    internal Func<Task>? BeforeFinalCloseForSmoke { get; set; }
    internal async Task CloseForSmokeAsync()
    {
        // 诊断也走完整窗口释放；真实启动测量不改用户窗口位置。
        // finalClose 先置位，随后写报告、Close，不再触及已释放的 SettingsStore。
        closing = true;
        try { await ShutdownResourcesAsync(savePlacement: false); }
        finally { finalClose = true; }
        if (ShutdownFailureForSmoke is { } error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }
#endif

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);
}
