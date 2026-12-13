using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Mambo.App.Images;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Mambo.App.Views;
using Mambo.App.Views.Controls;
using Mambo.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using WinRT;

namespace Mambo.App.Debug;

internal static partial class UiLabSmoke
{
    private static async Task RunMotionAsync(MainWindow window, UiInputProbe input, MotionReport report, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        var navigation = window.Services.GetRequiredService<Navigator>();
        var original = navigation.Current.Route;
        try
        {
            await RunPlaybackSettingsAsync(window, input, report, token);
            await RunImageResolutionAsync(window, report, token);
            await RunPopupMotionAsync(window, input, report, token);
            await RunHeroMotionAsync(window, input, report, token);
            await RunMediaReadinessMotionAsync(window, input, report, token);
            await RunCardAndRailMotionAsync(window, input, report, token);
            report.Stage = "Completed";
        }
        catch (Exception error)
        {
            report.FailureKind = error is UiInputProbe.InputFailure ? error.Message : error.GetType().Name;
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (window.Shell.CreatedDialog is { } dialog)
            {
                do
                {
                    if (dialog.IsPresented) InvokeMotionButton(dialog.FindName("CancelButton").As<Button>());
                    await AwaitNextRenderingAsync(cleanup.Token);
                    await dialog.PendingTransition.WaitAsync(cleanup.Token);
                    await AwaitNextRenderingAsync(cleanup.Token);
                } while (dialog.IsPresented || window.Services.GetRequiredService<DialogService>().IsOpen);
            }
            var playback = window.Services.GetRequiredService<IPlaybackService>();
            if (playback.Current is { } session)
                await session.CloseAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            await window.Shell.PendingPresentation.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
            navigation.Navigate(original);
            await window.Shell.PageHost.PendingTransition.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
            report.ElapsedMilliseconds = elapsed.Elapsed.TotalMilliseconds;
        }
        report.Passed = report.FailureKind.Length == 0;
    }

    private static void MotionCheck(MotionReport report, string name, bool passed)
    {
        report.Stage = name;
        report.Checks[name] = passed;
        if (!passed) throw new InvalidOperationException(name);
    }

    private static async Task MotionUntilAsync(Func<bool> ready, CancellationToken token, double seconds = 3)
    {
        var watch = Stopwatch.StartNew();
        while (!ready())
        {
            if (watch.Elapsed.TotalSeconds > seconds) throw new TimeoutException();
            await AwaitNextRenderingAsync(token);
        }
    }

    private static void InvokeMotionButton(Button button)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException("MotionInvokeUnavailable");
        invoke.Invoke();
    }

    private static Task ClickMotionAsync(UiInputProbe input, FrameworkElement element, CancellationToken token) =>
        input.ClickAsync(element, new Point(element.ActualWidth / 2, element.ActualHeight / 2), token);

    private static IEnumerable<T> MotionDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in MotionDescendants<T>(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static async Task RunPopupMotionAsync(MainWindow window, UiInputProbe input, MotionReport report, CancellationToken token)
    {
        var page = await OpenMotionLibraryAsync(window, token);
        var scroller = page.FindName("Scroller").As<ScrollView>();
        var body = page.FindName("BodyHost").As<Grid>();
        var filters = page.FindName("FilterPanel").As<FrameworkElement>();
        var button = page.FindName("FilterButton").As<FrameworkElement>();
        page.ViewModel.FiltersOpen = false;
        await page.PendingFilterTransition.WaitAsync(token);
        var target = Math.Min(500, scroller.ScrollableHeight);
        scroller.JumpTo(target);
        await MotionUntilAsync(() => Math.Abs(scroller.VerticalOffset - target) < 1, token);
        var offset = scroller.VerticalOffset;
        report.Stage = "FilterReversal";
        await ClickMotionAsync(input, button, token);
        // SendInput queues the click; a Rendering callback is not an input-pump barrier.
        // Observe the opened state and occupied layout while the transition is live.
        await MotionUntilAsync(() => page.ViewModel.FiltersOpen &&
            (!Motion.AnimationsEnabled || page.IsFilterTransitioning &&
                Math.Abs(scroller.ActualHeight - body.ActualHeight + scroller.Margin.Top + scroller.Margin.Bottom) <= 2), token);
        var entering = page.PendingFilterTransition;
        MotionCheck(report, "FilterOccupiesWithoutDisablingItsButton", page.ViewModel.FiltersOpen && button.IsHitTestVisible &&
            (!Motion.AnimationsEnabled || !scroller.IsHitTestVisible && filters.Visibility == Visibility.Visible &&
                Math.Abs(scroller.ActualHeight - body.ActualHeight + scroller.Margin.Top + scroller.Margin.Bottom) <= 2));
        page.ViewModel.FiltersOpen = false;
        var leaving = page.PendingFilterTransition;
        page.ViewModel.FiltersOpen = true;
        await page.PendingFilterTransition.WaitAsync(token);
        await entering.WaitAsync(token);
        await leaving.WaitAsync(token);
        MotionCheck(report, "FilterLatestOpenPreservesScroll", filters.Visibility == Visibility.Visible && scroller.Margin.Top > 4 &&
            !page.IsFilterTransitioning && scroller.IsHitTestVisible && Math.Abs(scroller.VerticalOffset - offset) <= 2);
        page.ViewModel.FiltersOpen = false;
        body.Width = Math.Max(360, body.ActualWidth - 40);
        await AwaitNextRenderingAsync(token);
        await page.PendingFilterTransition.WaitAsync(token);
        await AwaitNextRenderingAsync(token);
        report.Measurements["FilterScrollBefore"] = offset;
        report.Measurements["FilterScrollAfterResize"] = scroller.VerticalOffset;
        report.Measurements["FilterMarginAfterResize"] = scroller.Margin.Top;
        MotionCheck(report, "FilterResizeSettlesLatestClosed", filters.Visibility == Visibility.Collapsed &&
            !page.IsFilterTransitioning && Math.Abs(scroller.Margin.Top - 4) <= 0.1 &&
            Math.Abs(scroller.VerticalOffset - Math.Clamp(offset, 0, scroller.ScrollableHeight)) <= 2);
        body.Width = double.NaN;
        await AwaitNextRenderingAsync(token);

        await RunSortMotionAsync(window, page, input, report, token);
        await RunDialogMotionAsync(window, input, report, token);
    }

    private static async Task<LibraryPage> OpenMotionLibraryAsync(MainWindow window, CancellationToken token)
    {
        var services = window.Services;
        var navigation = services.GetRequiredService<Navigator>();
        using var libraries = services.GetRequiredService<ILibraryService>().ObserveLibraries(token);
        await libraries.RefreshAsync(token);
        var movieLibrary = libraries.Current.First(item => item.Kind == LibraryKind.Movies);
        navigation.Navigate(Route.Library(movieLibrary.Id));
        await window.Shell.PageHost.PendingTransition.WaitAsync(token);
        var page = window.Shell.PageHost.CurrentPage.As<LibraryPage>();
        await MotionUntilAsync(() => page.ViewModel.Cards.IsInitialized, token);
        await AwaitNextRenderingAsync(token);
        return page;
    }

    private static async Task RunLibrarySortOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new MotionReport();
        using var input = new UiInputProbe(window);
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            var page = await OpenMotionLibraryAsync(window, token);
            await RunSortMotionAsync(window, page, input, report, token, Path.GetDirectoryName(Path.GetFullPath(reportPath)));
            report.Passed = report.FailureKind.Length == 0;
            report.Stage = report.Passed ? "Completed" : "PhysicalInputUnavailable";
        }
        catch (Exception error)
        {
            report.FailureKind = error is UiInputProbe.InputFailure
                ? $"{error.Message} ({input.LastInterference})"
                : error.GetType().Name;
        }
        finally
        {
            var path = Path.GetFullPath(reportPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, UiLabJsonContext.Default.MotionReport), CancellationToken.None);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }

    private static async Task RunHeroDotsOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new MotionReport();
        var path = Path.GetFullPath(reportPath);
        var directory = Path.GetDirectoryName(path)!;
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            var services = window.Services;
            var settings = services.GetRequiredService<ISettingsService>();
            var navigation = services.GetRequiredService<Navigator>();
            var backdrop = window.Shell.FindName("HeroBackdrop").As<HeroBackdropPresenter>();
            navigation.Navigate(Route.Home);
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            await MotionUntilAsync(() => window.Shell.PageHost.CurrentPage is HomePage { Carousel.Count: >= 2 }, token);
            var home = window.Shell.PageHost.CurrentPage.As<HomePage>();
            var hero = home.Carousel;
            await SettleHeroAsync(hero, backdrop, token);
            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light }, token);
            await MotionUntilAsync(() => home.ActualTheme == ElementTheme.Light, token);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "HeroDotsVisibleOnHome", hero.Dots.Visibility == Visibility.Visible && HeroCueMatches(hero, 0));
            await ShotAsync(window, directory, "home-hero-light", new UiLabReport(), token);

            var target = Math.Min(2, hero.Count - 1);
            await SelectHeroAsync(hero, target, token);
            await SettleHeroAsync(hero, backdrop, token);
            MotionCheck(report, "HeroDotsSwitchSlide", HeroCueMatches(hero, target));
            await ShotAsync(window, directory, "home-hero-switched-light", new UiLabReport(), token);

            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Dark }, token);
            await MotionUntilAsync(() => home.ActualTheme == ElementTheme.Dark, token);
            await SelectHeroAsync(hero, 1, token);
            await SettleHeroAsync(hero, backdrop, token);
            MotionCheck(report, "HeroDotsDarkThemeSwitch", HeroCueMatches(hero, 1));
            await ShotAsync(window, directory, "home-hero-dark", new UiLabReport(), token);
            await CheckHeroTitleTransitionAsync(window, hero, report, token);

            navigation.Navigate(Route.Settings);
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            var settingsPage = window.Shell.PageHost.CurrentPage.As<SettingsPage>();
            var toggle = settingsPage.FindName("AutomaticUpdateSwitch").As<ToggleSwitch>();
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(toggle) ?? new ToggleSwitchAutomationPeer(toggle);
            var togglePattern = peer.GetPattern(PatternInterface.Toggle) as IToggleProvider;
            MotionCheck(report, "SoftSwitchSupportsTogglePattern", togglePattern is not null);
            var before = toggle.IsOn;
            await Task.Delay(260, token);
            await ShotAsync(window, directory, "settings-switch-on-dark", new UiLabReport(), token);
            var onKnobX = ReadSwitchKnobX(toggle);
            togglePattern!.Toggle();
            await MotionUntilAsync(() => toggle.IsOn != before, token);
            await Task.Delay(320, token);
            var offKnobX = ReadSwitchKnobX(toggle);
            MotionCheck(report, "SoftSwitchKnobPositionsCorrectly",
                before ? (onKnobX >= 19.5 && offKnobX <= 0.5) : (offKnobX >= 19.5 && onKnobX <= 0.5));
            await ShotAsync(window, directory, "settings-switch-dark", new UiLabReport(), token);
            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light }, token);
            await MotionUntilAsync(() => settingsPage.ActualTheme == ElementTheme.Light, token);
            await Task.Delay(320, token);
            await ShotAsync(window, directory, "settings-switch-light", new UiLabReport(), token);
            togglePattern.Toggle();
            await MotionUntilAsync(() => toggle.IsOn == before, token);
            await Task.Delay(320, token);
            var restoredKnobX = ReadSwitchKnobX(toggle);
            MotionCheck(report, "SoftSwitchRestoresState", toggle.IsOn == before && Math.Abs(restoredKnobX - onKnobX) < 0.5);
            await ShotAsync(window, directory, "settings-switch-on-light", new UiLabReport(), token);

            report.Passed = true;
            report.Stage = "Completed";
        }
        catch (Exception error)
        {
            report.FailureKind = error.GetType().Name;
        }
        finally
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, UiLabJsonContext.Default.MotionReport), CancellationToken.None);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }

    private static async Task CheckHeroTitleTransitionAsync(MainWindow window, HeroCarousel hero, MotionReport report, CancellationToken token)
    {
        var shell = window.Shell;
        var navigation = window.Services.GetRequiredService<Navigator>();
        var center = shell.FindName("CenterContent").As<ContentPresenter>();
        var title = shell.FindName("TitleLabel").As<TextBlock>();
        var animate = Motion.AnimationsEnabled && window.Services.GetRequiredService<WindowContext>().IsActive;
        report.Measurements["HeroTitleAnimationsEnabled"] = animate ? 1 : 0;
        bool DotsRestored() => ReferenceEquals(center.Content, hero.Dots) && center.Visibility == Visibility.Visible &&
            center.IsHitTestVisible && shell.PassthroughElements.Contains(center) &&
            title.Visibility == Visibility.Collapsed && title.Text.Length == 0;

        await MotionUntilAsync(() => !shell.IsTitleTransitioning && DotsRestored(), token);
        window.Services.GetRequiredService<BrowseTransitionCoordinator>().OpenHero(hero.DisplayedSlide!);
        MotionCheck(report, "HeroDotsReleaseInputBeforeExit", !center.IsHitTestVisible && !shell.PassthroughElements.Contains(center) &&
            (!animate || shell.IsTitleTransitioning && ReferenceEquals(center.Content, hero.Dots) && title.Visibility == Visibility.Collapsed));
        await shell.PageHost.PendingTransition.WaitAsync(token);
        await MotionUntilAsync(() => !shell.IsTitleTransitioning && title.Text.Length > 0, token);
        MotionCheck(report, "HeroTitleReplacesDots", shell.PageHost.CurrentPage is DetailPage detail && title.Text == detail.ViewModel.Title &&
            title.Visibility == Visibility.Visible && center.Content is null && center.Visibility == Visibility.Collapsed);

        var previous = title.Text;
        navigation.GoBack();
        MotionCheck(report, "HeroTitleRemainsDuringExit", animate
            ? shell.IsTitleTransitioning && title.Text == previous && title.Visibility == Visibility.Visible && center.Content is null
            : DotsRestored());
        await shell.PageHost.PendingTransition.WaitAsync(token);
        await MotionUntilAsync(() => !shell.IsTitleTransitioning && DotsRestored(), token);
        MotionCheck(report, "HeroTitleReversesDuringNavigation", navigation.GoForward() &&
            shell.PageHost.CurrentPage is DetailPage && (!animate || shell.IsTitleTransitioning) && navigation.GoBack());
        await shell.PageHost.PendingTransition.WaitAsync(token);
        await MotionUntilAsync(() => !shell.IsTitleTransitioning, token);
        MotionCheck(report, "HeroTitleReversalRestoresInteractiveDots", shell.PageHost.CurrentPage is HomePage && DotsRestored());
    }

    private static async Task RunPlayerRedesignOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new MotionReport();
        var path = Path.GetFullPath(reportPath);
        var directory = Path.GetDirectoryName(path)!;
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            var services = window.Services;
            var settings = services.GetRequiredService<ISettingsService>();
            var playback = services.GetRequiredService<IPlaybackService>();
            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light, EpisodePanelCollapsed = false, UseEpisodeGrid = true }, token);
            await MotionUntilAsync(() => window.Shell.ActualTheme == ElementTheme.Light, token);
            await AwaitNextRenderingAsync(token);

            var session = await playback.PlayAsync(new PlayRequest("demo-series-001"), token);
            await MotionUntilAsync(() => !window.Shell.IsTransitioning && window.Shell.ActivePlayer is { IsLoaded: true } active &&
                ReferenceEquals(active.Session, session) && active.ViewModel.CanControl, token);
            var player = window.Shell.ActivePlayer!;
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "PlaybackKeepsLightShellTheme", window.Shell.IsPlayerFacing && window.Shell.ActualTheme == ElementTheme.Light);

            if (!session.Snapshot.IsPaused) await session.TogglePauseAsync(token);
            await MotionUntilAsync(() => player.ViewModel.IsPaused, token);
            player.ShowControlsForSmoke();
            await Task.Delay(320, token);
            await ShotAsync(window, directory, "player-light-grid", new UiLabReport(), token);

            player.SetEpisodeGridForSmoke(false);
            player.SetVolumePointerInside(popup: false, inside: true);
            await Task.Delay(260, token);
            var volumePopup = player.FindName("VolumePopup").As<Border>();
            MotionCheck(report, "VolumePopupOpensWithList", volumePopup.Visibility == Visibility.Visible && !player.EpisodeGridVisible);
            await ShotAsync(window, directory, "player-light-list-volume", new UiLabReport(), token);
            player.SetVolumePointerInside(popup: false, inside: false);
            await Task.Delay(120, token);

            var subPanel = player.ShowMenuForSmoke(tracks: true);
            await MotionUntilAsync(() => player.HasOpenMenu && subPanel.Editor is not null, token);
            await Task.Delay(260, token);
            await ShotAsync(window, directory, "player-light-subtitles", new UiLabReport(), token);

            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Dark }, token);
            await MotionUntilAsync(() => window.Shell.ActualTheme == ElementTheme.Dark, token);
            player.SetEpisodeGridForSmoke(true);
            player.ShowBulletChatPanelForSmoke();
            await Task.Delay(260, token);
            await ShotAsync(window, directory, "player-dark-bulletchat", new UiLabReport(), token);

            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light }, token);
            var previousTitle = player.ViewModel.ShellTitle;
            var other = session.Snapshot.Entries.First(entry => entry.ItemId != session.Snapshot.Entry?.ItemId);
            await session.SelectEntryAsync(other.ItemId, token);
            await MotionUntilAsync(() => player.ViewModel.ShellTitle != previousTitle, token);
            MotionCheck(report, "EpisodeTitleStartsTransition", Motion.AnimationsEnabled && services.GetRequiredService<WindowContext>().IsActive
                ? window.Shell.IsTitleTransitioning
                : window.Shell.ViewModel.TitleText == player.ViewModel.ShellTitle);
            await session.CloseAsync(cancellationToken: token);
            MotionCheck(report, "PlayerExitSettlesEpisodeTitle", !window.Shell.IsTitleTransitioning);
            await MotionUntilAsync(() => playback.Current is null && window.Shell.ActivePlayer is null && !window.Shell.IsTransitioning, token);
            MotionCheck(report, "PlayerExitRestoresHomeTitleBar", window.Shell.ViewModel.TitleText.Length == 0 &&
                window.Shell.FindName("CenterContent").As<ContentPresenter>().IsHitTestVisible);
            await MotionUntilAsync(() => window.Shell.ActualTheme == ElementTheme.Light, token);
            MotionCheck(report, "PlaybackExitKeepsLightTheme", !window.Shell.IsPlayerFacing && window.Shell.ActualTheme == ElementTheme.Light);

            report.Passed = report.Checks.Values.All(value => value);
            report.Stage = "Completed";
        }
        catch (Exception error)
        {
            report.FailureKind = error.GetType().Name;
        }
        finally
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, UiLabJsonContext.Default.MotionReport), CancellationToken.None);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }

    private static async Task RunDetailRedesignOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new MotionReport();
        var path = Path.GetFullPath(reportPath);
        var directory = Path.GetDirectoryName(path)!;
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            var services = window.Services;
            var settings = services.GetRequiredService<ISettingsService>();
            var navigation = services.GetRequiredService<Navigator>();
            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light }, token);
            await MotionUntilAsync(() => window.Shell.ActualTheme == ElementTheme.Light, token);
            await AwaitNextRenderingAsync(token);

            navigation.Navigate(Route.Detail("demo-series-001"));
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            await MotionUntilAsync(() => window.Shell.PageHost.CurrentPage is DetailPage
                { ViewModel: { HasContent: true, Seasons.Count: >= 3, Episodes.Count: >= 4 } }, token);
            var detail = window.Shell.PageHost.CurrentPage.As<DetailPage>();
            await Task.Delay(320, token);
            await AwaitNextRenderingAsync(token);

            var logoArea = detail.FindName("LogoArea").As<FrameworkElement>();
            var playButton = detail.FindName("PlayButton").As<Button>();
            var replayButton = detail.FindName("ReplayButton").As<Button>();
            var firstCard = MotionDescendants<EpisodeCard>(detail).FirstOrDefault();
            var playReveal = firstCard?.FindName("PlayButtonReveal") as Grid;
            MotionCheck(report, "DetailSeriesHeroAndActionsReady",
                logoArea.ActualWidth >= 40 && logoArea.ActualHeight >= 24 &&
                playButton.Visibility == Visibility.Visible && replayButton.Visibility == Visibility.Visible &&
                detail.PlayProgressVisible && detail.ViewModel.HasContextLine && detail.ViewModel.HasContextDot);
            MotionCheck(report, "EpisodePlayButtonHiddenAtRest",
                playReveal is not null && !playReveal.IsHitTestVisible);
            await ShotAsync(window, directory, "detail-series-light", new UiLabReport(), token);

            // 验证滚下后同时展示分段季条、选中态与进度条剧集卡，以及演职人员轨
            var scroller = detail.FindName("Scroller").As<ScrollView>();
            scroller.JumpTo(Math.Min(320, scroller.ScrollableHeight));
            await Task.Delay(260, token);
            await AwaitNextRenderingAsync(token);
            await ShotAsync(window, directory, "detail-series-scrolled-light", new UiLabReport(), token);

            // 验证深色主题下详情页整体表现
            scroller.JumpTo(0);
            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Dark }, token);
            await MotionUntilAsync(() => detail.ActualTheme == ElementTheme.Dark, token);
            await Task.Delay(300, token);
            await AwaitNextRenderingAsync(token);
            await ShotAsync(window, directory, "detail-series-dark", new UiLabReport(), token);

            // 验证电影详情页（无季/集区块、单主按钮、下方紧接演职人员）
            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light }, token);
            await MotionUntilAsync(() => window.Shell.ActualTheme == ElementTheme.Light, token);
            navigation.Navigate(Route.Detail("demo-movie-0001"));
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            await MotionUntilAsync(() => window.Shell.PageHost.CurrentPage is DetailPage
                { ViewModel: { HasContent: true, ShowEpisodeSection: false, HasPeople: true } }, token);
            var movieDetail = window.Shell.PageHost.CurrentPage.As<DetailPage>();
            await Task.Delay(320, token);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "DetailMovieCleanSingleActionAndCast",
                !movieDetail.ViewModel.ShowEpisodeSection && !movieDetail.ViewModel.CanReplay && movieDetail.ViewModel.HasPeople);
            await ShotAsync(window, directory, "detail-movie-light", new UiLabReport(), token);

            report.Passed = report.Checks.Values.All(value => value);
            report.Stage = "Completed";
        }
        catch (Exception error)
        {
            report.FailureKind = error.GetType().Name;
        }
        finally
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, UiLabJsonContext.Default.MotionReport), CancellationToken.None);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }

    private static async Task RunBrowsePolishOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new MotionReport();
        var path = Path.GetFullPath(reportPath);
        var directory = Path.GetDirectoryName(path)!;
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            var services = window.Services;
            var settings = services.GetRequiredService<ISettingsService>();
            var navigation = services.GetRequiredService<Navigator>();
            var backdrop = window.Shell.FindName("HeroBackdrop").As<HeroBackdropPresenter>();
            await CheckGridSkeletonsAsync(window, report, token);
            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light }, token);
            await MotionUntilAsync(() => window.Shell.ActualTheme == ElementTheme.Light, token);

            navigation.Navigate(Route.Home);
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            await MotionUntilAsync(() => window.Shell.PageHost.CurrentPage is HomePage { Carousel.Count: >= 2 }, token);
            var home = window.Shell.PageHost.CurrentPage.As<HomePage>();
            await SettleHeroAsync(home.Carousel, backdrop, token);
            await MotionUntilAsync(() => MotionDescendants<LandscapeCard>(home).Any(card => card.IsLoaded), token);
            var firstLandscape = MotionDescendants<LandscapeCard>(home).First();
            var landscapeReveal = firstLandscape.FindName("PlayButtonReveal") as Grid;
            MotionCheck(report, "HomeLandscapePlayButtonHiddenAtRest",
                landscapeReveal is not null && !landscapeReveal.IsHitTestVisible);
            await Task.Delay(260, token);
            await ShotAsync(window, directory, "stage4-home-light", new UiLabReport(), token);

            var libraryPage = await OpenMotionLibraryAsync(window, token);
            libraryPage.ViewModel.FiltersOpen = true;
            await libraryPage.PendingFilterTransition.WaitAsync(token);
            await MotionUntilAsync(() => libraryPage.ViewModel.GenreChips.Count > 1, token);
            libraryPage.ViewModel.Toggle(libraryPage.ViewModel.GenreChips[1]);
            await MotionUntilAsync(() => libraryPage.ViewModel.HasFilters && !libraryPage.ViewModel.IsApplying, token);
            await Task.Delay(260, token);
            var activeDot = libraryPage.FindName("FilterActiveDot").As<FrameworkElement>();
            MotionCheck(report, "LibraryActiveFilterDotVisible",
                activeDot.Visibility == Visibility.Visible && libraryPage.ViewModel.HasFilters);
            await ShotAsync(window, directory, "stage4-library-filters-light", new UiLabReport(), token);

            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Dark }, token);
            await MotionUntilAsync(() => libraryPage.ActualTheme == ElementTheme.Dark, token);
            await Task.Delay(260, token);
            await ShotAsync(window, directory, "stage4-library-dark", new UiLabReport(), token);

            libraryPage.ViewModel.Toggle(libraryPage.ViewModel.GenreChips[0]);
            await MotionUntilAsync(() => !libraryPage.ViewModel.HasFilters && !libraryPage.ViewModel.IsApplying, token);
            MotionCheck(report, "FilterActiveDotClearsWithAllChip",
                !libraryPage.ViewModel.HasFilters && activeDot.Visibility == Visibility.Collapsed);

            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light }, token);
            await MotionUntilAsync(() => window.Shell.ActualTheme == ElementTheme.Light, token);
            await CheckChineseTitleAsync(window, report, token);
            await ShotAsync(window, directory, "stage4-search-light", new UiLabReport(), token);

            report.Passed = report.Checks.Values.All(value => value);
            report.Stage = "Completed";
        }
        catch (Exception error)
        {
            report.FailureKind = error.GetType().Name;
        }
        finally
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, UiLabJsonContext.Default.MotionReport), CancellationToken.None);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }

    private static async Task RunStage5AuditOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new MotionReport();
        var path = Path.GetFullPath(reportPath);
        var directory = Path.GetDirectoryName(path)!;
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            var services = window.Services;
            var settings = services.GetRequiredService<ISettingsService>();
            var navigation = services.GetRequiredService<Navigator>();
            var dialogs = services.GetRequiredService<DialogService>();
            var toasts = services.GetRequiredService<ToastService>();
            var playback = services.GetRequiredService<IPlaybackService>();

            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light, EpisodePanelCollapsed = false, UseEpisodeGrid = true }, token);
            await MotionUntilAsync(() => window.Shell.ActualTheme == ElementTheme.Light, token);
            navigation.Navigate(Route.Settings);
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            await MotionUntilAsync(() => window.Shell.PageHost.CurrentPage is SettingsPage, token);
            await Task.Delay(260, token);
            var settingsPage = window.Shell.PageHost.CurrentPage.As<SettingsPage>();
            var thumbBrush = XamlResources.SolidColorBrush(Application.Current.Resources, "SegmentThumbBrush");
            MotionCheck(report, "LightSegmentThumbIsSoftNeutralNotSolidWhite", thumbBrush.Color != Windows.UI.Color.FromArgb(255, 255, 255, 255));
            MotionCheck(report, "PopupCornerRadiusRefinedTo14", ((CornerRadius)Application.Current.Resources["PopupCornerRadius"]).TopLeft == 14);
            await ShotAsync(window, directory, "stage5-settings-light", new UiLabReport(), token);

            // 弹窗与通知浅色预览
            var confirmTask = dialogs.ConfirmAsync(new ConfirmRequest("断开当前服务器？", "断开后可随时重新登录其他 Emby 服务器。", "断开连接", danger: true));
            toasts.Show(ToastKind.Info, "设置已保存", "知道了");
            var dialogHost = window.Shell.FindName("Dialogs").As<DialogHost>();
            await dialogHost.PendingTransition.WaitAsync(token);
            await Task.Delay(220, token);
            await ShotAsync(window, directory, "stage5-dialog-toast-light", new UiLabReport(), token);
            InvokeMotionButton(dialogHost.FindName("CancelButton").As<Button>());
            await confirmTask.WaitAsync(token);
            foreach (var item in toasts.Items.ToArray()) toasts.Dismiss(item);

            // 设置页深色预览
            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Dark }, token);
            await MotionUntilAsync(() => settingsPage.ActualTheme == ElementTheme.Dark, token);
            await Task.Delay(260, token);
            await ShotAsync(window, directory, "stage5-settings-dark", new UiLabReport(), token);

            // 播放页浅色选集切格（验证无白底胶囊块）
            await settings.UpdateAsync(value => value with { ThemeMode = SettingsThemeMode.Light }, token);
            await MotionUntilAsync(() => window.Shell.ActualTheme == ElementTheme.Light, token);
            var session = await playback.PlayAsync(new PlayRequest("demo-series-001"), token);
            await MotionUntilAsync(() => !window.Shell.IsTransitioning && window.Shell.ActivePlayer is { IsLoaded: true } active &&
                ReferenceEquals(active.Session, session) && active.ViewModel.CanControl, token);
            var player = window.Shell.ActivePlayer!;
            if (!session.Snapshot.IsPaused) await session.TogglePauseAsync(token);
            await MotionUntilAsync(() => player.ViewModel.IsPaused, token);
            player.ShowControlsForSmoke();
            await Task.Delay(260, token);
            await ShotAsync(window, directory, "stage5-player-light-segment", new UiLabReport(), token);
            await session.CloseAsync(cancellationToken: token);
            await MotionUntilAsync(() => playback.Current is null && window.Shell.ActivePlayer is null && !window.Shell.IsTransitioning, token);

            report.Passed = report.Checks.Values.All(value => value);
            report.Stage = "Completed";
        }
        catch (Exception error)
        {
            report.FailureKind = error.GetType().Name;
        }
        finally
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, UiLabJsonContext.Default.MotionReport), CancellationToken.None);
            await window.CloseForSmokeAsync();
            window.Close();
        }
    }

    private static double ReadSwitchKnobX(ToggleSwitch toggle)
    {
        var area = FindDescendant<FrameworkElement>(toggle, "SwitchAreaGrid");
        var knob = FindDescendant<FrameworkElement>(toggle, "SwitchKnob");
        if (area is null || knob is null) return -1;
        return knob.TransformToVisual(area).TransformPoint(new Point(0, 0)).X;
    }

    private static T? FindDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && match.Name == name) return match;
            if (FindDescendant<T>(child, name) is { } nested) return nested;
        }
        return null;
    }

    private static async Task RunSortMotionAsync(MainWindow window, LibraryPage page, UiInputProbe input, MotionReport report,
        CancellationToken token, string? screenshotDirectory = null)
    {
        var navigation = window.Services.GetRequiredService<Navigator>();
        var scroller = page.FindName("Scroller").As<ScrollView>();
        var sortButton = page.FindName("SortButton").As<Button>();
        var sortMenu = page.FindName("SortMenu").As<FrameworkElement>();
        var sortOptions = page.FindName("SortOptions").As<StackPanel>();
        Point PositionOf(FrameworkElement element) => element.TransformToVisual(page).TransformPoint(new Point(0, 0));
        bool RemainsAt(FrameworkElement element, Point start)
        {
            var current = PositionOf(element);
            return Math.Abs(current.X - start.X) < 0.5 && Math.Abs(current.Y - start.Y) < 0.5;
        }
        var sortOrigin = PositionOf(sortButton);
        var resultsOrigin = PositionOf(scroller);
        if (screenshotDirectory is not null)
            await CaptureSortThemeAsync(SettingsThemeMode.Light, ElementTheme.Light, "sort-light-collapsed");
        async Task OpenSortAsync(string scenario)
        {
            report.Stage = scenario;
            InvokeMotionButton(sortButton);
            await MotionUntilAsync(() => page.IsSortOpen, token);
            await page.PendingSortTransition.WaitAsync(token);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, scenario, page.IsSortOpen && page.IsSortPresented && page.GlobalSortHandlersAttached);
        }
        await OpenSortAsync("SortInitialOpen");
        var menuOrigin = PositionOf(sortMenu);
        MotionCheck(report, "SortExpansionKeepsSurfaceAndResultsInPlace",
            sortMenu.Visibility == Visibility.Visible &&
            PageInputScope.Contains(sortMenu, sortOptions) &&
            menuOrigin.Y > sortOrigin.Y + sortButton.ActualHeight &&
            Math.Abs(menuOrigin.X - sortOrigin.X) < 0.5 &&
            RemainsAt(sortButton, sortOrigin) && RemainsAt(scroller, resultsOrigin));
        // 列表里也有当前排序（打勾的那项），验收点击最下方的未选选项。
        var option = sortOptions.Children.OfType<Button>()
            .Last(button => button.Tag is SortOptionViewModel { IsSelected: false });
        var optionCenter = option.TransformToVisual(null).TransformPoint(new Point(option.ActualWidth / 2, option.ActualHeight / 2));
        MotionCheck(report, "SortOptionIsHitTestableOverResults",
            VisualTreeHelper.FindElementsInHostCoordinates(optionCenter, page).Any(element => PageInputScope.Contains(option, element)));
        var physicalInput = true;
        if (screenshotDirectory is not null)
        {
            await CaptureSortThemeAsync(SettingsThemeMode.Light, ElementTheme.Light, "sort-light");
            await CaptureSortThemeAsync(SettingsThemeMode.Dark, ElementTheme.Dark, "sort-dark");
            report.Stage = "AcquireWindow";
            try { await input.AcquireAsync(token); }
            catch (UiInputProbe.InputFailure error) when (error.Message is "UiInputTargetOccluded" or "UiInputForegroundUnavailable")
            {
                physicalInput = false;
                report.FailureKind = $"{error.Message} ({input.LastInterference})";
            }
        }
        InvokeMotionButton(sortButton);
        await MotionUntilAsync(() => !page.IsSortOpen, token);
        var previousClose = page.PendingSortTransition;
        MotionCheck(report, "SortRetiresBeforePhysicalDismiss", !page.IsSortOpen && !page.GlobalSortHandlersAttached && sortButton.IsHitTestVisible &&
            (previousClose.IsCompleted || page.IsSortPresented));
        InvokeMotionButton(sortButton);
        await MotionUntilAsync(() => page.IsSortOpen, token);
        await previousClose.WaitAsync(token);
        await page.PendingSortTransition.WaitAsync(token);
        MotionCheck(report, "SortReopenRejectsOldClose", page.IsSortOpen && page.IsSortPresented && page.GlobalSortHandlersAttached);
        var entry = navigation.Current;
        if (physicalInput) await input.KeyAsync(VirtualKey.Escape, token);
        else InvokeMotionButton(sortButton);
        await MotionUntilAsync(() => !page.IsSortOpen, token);
        await page.PendingSortTransition.WaitAsync(token);
        await AwaitNextRenderingAsync(token);
        MotionCheck(report, physicalInput ? "SortPopupEscapeStaysOnPage" : "SortToggleStaysOnPage",
            !page.IsSortPresented && !page.GlobalSortHandlersAttached && ReferenceEquals(entry, navigation.Current));
        MotionCheck(report, "SortCollapseRestoresSurfaceHeight",
            !page.IsSortPresented && RemainsAt(sortButton, sortOrigin) && RemainsAt(scroller, resultsOrigin));
        if (physicalInput)
        {
            await OpenSortAsync("SortReopenAfterPopupEscape");
            window.Shell.FindName("MinimizeButton").As<Button>().Focus(FocusState.Programmatic);
            await input.KeyAsync(VirtualKey.Escape, token);
            await MotionUntilAsync(() => !page.IsSortOpen, token);
            await page.PendingSortTransition.WaitAsync(token);
            MotionCheck(report, "SortRootEscapeStaysOnPage", !page.IsSortPresented && !page.GlobalSortHandlersAttached && ReferenceEquals(entry, navigation.Current));
        }
        await OpenSortAsync("SortReopenBeforeSelection");
        var replacementCount = 0;
        void Replaced(object? sender, EventArgs args) => replacementCount++;
        page.ViewModel.ResultsReplaced += Replaced;
        try
        {
            var label = option.Tag.As<SortOptionViewModel>().Label;
            report.Stage = physicalInput ? "SortOptionReceivesPointer" : "SortOptionReceivesInvoke";
            if (physicalInput) await ClickMotionAsync(input, option, token);
            else InvokeMotionButton(option);
            await MotionUntilAsync(() => !page.IsSortOpen && page.ViewModel.SortLabel == label, token);
            // 选项已经提交；再调用旧选项验证退场时的重复请求。
            InvokeMotionButton(option);
            await MotionUntilAsync(() => replacementCount != 0, token);
            await page.PendingSortTransition.WaitAsync(token);
            MotionCheck(report, "SortSelectionCommitsOnce", replacementCount == 1 && !page.IsSortPresented && !page.GlobalSortHandlersAttached);
        }
        finally { page.ViewModel.ResultsReplaced -= Replaced; }
        if (physicalInput)
        {
            await OpenSortAsync("SortReopenAfterSelection");
            await input.ClickAsync(page, new Point(12, 12), token);
            // Observe the queued input before capturing the close transition task.
            await MotionUntilAsync(() => !page.IsSortOpen, token);
            await page.PendingSortTransition.WaitAsync(token);
            MotionCheck(report, "SortOutsidePressDismisses", !page.IsSortPresented && !page.GlobalSortHandlersAttached);
        }
        await OpenSortAsync("SortReopenBeforeLeaving");
        navigation.Navigate(Route.Settings);
        await window.Shell.PageHost.PendingTransition.WaitAsync(token);
        MotionCheck(report, "SortLeavingDoesNotRetainInput", !page.IsSortPresented && !page.GlobalSortHandlersAttached);

        async Task CaptureSortThemeAsync(SettingsThemeMode mode, ElementTheme actualTheme, string name)
        {
            report.Stage = name;
            var settings = window.Services.GetRequiredService<ISettingsService>();
            await settings.UpdateAsync(value => value with { ThemeMode = mode }, token);
            await MotionUntilAsync(() => page.ActualTheme == actualTheme, token);
            await ShotAsync(window, screenshotDirectory!, name, new UiLabReport(), token);
        }
    }

    private static async Task RunDialogMotionAsync(MainWindow window, UiInputProbe input, MotionReport report, CancellationToken token)
    {
        var services = window.Services;
        var navigation = services.GetRequiredService<Navigator>();
        report.Stage = "DialogQueue";
        var dialogs = services.GetRequiredService<DialogService>();
        window.Shell.Sidebar.FocusNavigation();
        var priorFocus = FocusManager.GetFocusedElement(window.Shell.XamlRoot);
        var first = dialogs.ConfirmAsync(new ConfirmRequest("第一项确认", "本地呈现诊断", "确认"));
        var dialog = window.Shell.CreatedDialog ?? throw new InvalidOperationException("首次确认没有创建对话框。");
        var second = dialogs.ConfirmAsync(new ConfirmRequest("第二项确认", "请求按队列呈现", "确认"));
        await dialog.PendingTransition.WaitAsync(token);
        await AwaitNextRenderingAsync(token);
        var softButton = dialog.FindName("CancelButton").As<Button>();
        var buttonSurface = VisualTreeHelper.GetChild(softButton, 0).As<FrameworkElement>();
        var boundsBeforePress = buttonSurface.TransformToVisual(dialog).TransformBounds(new Rect(0, 0, buttonSurface.ActualWidth, buttonSurface.ActualHeight));
        await input.PressLeftAsync(softButton, new Point(softButton.ActualWidth / 2, softButton.ActualHeight / 2), token);
        var boundsDuringPress = buttonSurface.TransformToVisual(dialog).TransformBounds(new Rect(0, 0, buttonSurface.ActualWidth, buttonSurface.ActualHeight));
        MotionCheck(report, "OrdinaryButtonPressDoesNotScale", Math.Abs(boundsBeforePress.Width - boundsDuringPress.Width) < 0.1 &&
            Math.Abs(boundsBeforePress.Height - boundsDuringPress.Height) < 0.1);
        await input.MoveAsync(dialog, new Point(32, 60), token);
        await input.ReleaseLeftAsync(token);
        InvokeMotionButton(dialog.FindName("ConfirmButton").As<Button>());
        InvokeMotionButton(dialog.FindName("CancelButton").As<Button>());
        await AwaitNextRenderingAsync(token);
        window.Shell.Sidebar.FocusNavigation();
        MotionCheck(report, "DialogRetirementKeepsModalFence", !Motion.AnimationsEnabled ||
            dialog.IsClosing && dialog.Visibility == Visibility.Visible && dialog.FocusFenceActive && !first.IsCompleted &&
            PageInputScope.Contains(dialog, FocusManager.GetFocusedElement(window.Shell.XamlRoot) as DependencyObject));
        MotionCheck(report, "DialogFirstCommandWins", await first.WaitAsync(token));
        await MotionUntilAsync(() => dialog.IsPresented && dialog.FindName("TitleText").As<TextBlock>().Text == "第二项确认", token);
        await dialog.PendingTransition.WaitAsync(token);
        InvokeMotionButton(dialog.FindName("CancelButton").As<Button>());
        MotionCheck(report, "DialogQueueCancelRestoresFocus", !await second.WaitAsync(token) && !dialog.IsPresented && !dialog.FocusFenceActive &&
            ReferenceEquals(priorFocus, FocusManager.GetFocusedElement(window.Shell.XamlRoot)));
        var escape = dialogs.ConfirmAsync(new ConfirmRequest("键盘取消", "本地呈现诊断", "确认"));
        await dialog.PendingTransition.WaitAsync(token);
        await input.KeyAsync(VirtualKey.Escape, token);
        MotionCheck(report, "DialogEscapeCancels", !await escape.WaitAsync(token) && !dialog.FocusFenceActive);
        var scrim = dialogs.ConfirmAsync(new ConfirmRequest("背景取消", "本地呈现诊断", "确认"));
        await dialog.PendingTransition.WaitAsync(token);
        var entry = navigation.Current;
        await input.ClickAsync(dialog, new Point(32, Math.Max(60, dialog.ActualHeight / 2)), token);
        MotionCheck(report, "DialogScrimCancelsWithoutBackgroundNavigation", !await scrim.WaitAsync(token) && ReferenceEquals(entry, navigation.Current));

        var overlay = window.Shell.FindName("OverlayLayer").As<Grid>();
        using (var disposableService = new DialogService())
        using (var disposableHost = new DialogHost())
        {
            disposableHost.Initialize(services.GetRequiredService<WindowContext>());
            disposableService.Attach(disposableHost);
            overlay.Children.Add(disposableHost);
            try
            {
                var active = disposableService.ConfirmAsync(new ConfirmRequest("释放中的请求", "本地呈现诊断", "确认"));
                var queued = disposableService.ConfirmAsync(new ConfirmRequest("排队中的请求", "本地呈现诊断", "确认"));
                await disposableHost.PendingTransition.WaitAsync(token);
                disposableHost.Dispose();
                disposableService.Dispose();
                MotionCheck(report, "DialogDisposeCompletesActiveAndQueuedFalse", !await active.WaitAsync(token) && !await queued.WaitAsync(token) &&
                    !disposableHost.FocusFenceActive && !disposableHost.IsPresented);
            }
            finally { overlay.Children.Remove(disposableHost); }
        }
        window.Shell.Sidebar.FocusNavigation();
        await RunToastMotionAsync(window, input, report, token);
    }

    private static async Task RunToastMotionAsync(MainWindow window, UiInputProbe input, MotionReport report, CancellationToken token)
    {
        report.Stage = "ToastRetirement";
        var overlay = window.Shell.FindName("OverlayLayer").As<Grid>();
        using var service = new ToastService();
        service.Attach(window.DispatcherQueue);
        using var host = new ToastHost(service, window.Services.GetRequiredService<WindowContext>());
        overlay.Children.Add(host);
        try
        {
            await AwaitNextRenderingAsync(token);
            var actions = 0;
            service.Show(ToastKind.Error, "持续错误提示");
            var persistent = service.Items[^1];
            service.Show(ToastKind.Info, "带操作的提示", "执行", () => actions++);
            var actionable = service.Items[^1];
            service.Show(ToastKind.Warning, "第三条提示");
            await host.PendingTransition.WaitAsync(token);
            var retiringNode = host.GetPresentedNode(actionable)!;
            var actionButton = MotionDescendants<Button>(retiringNode).First(item => item.Content is string text && text == "执行");
            InvokeMotionButton(actionButton);
            InvokeMotionButton(actionButton);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "ToastActionImmediateAndOnce", actions == 1 && !service.Items.Contains(actionable) &&
                (!Motion.AnimationsEnabled || host.ExitingCount == 1 && !retiringNode.IsHitTestVisible &&
                    AutomationProperties.GetAccessibilityView(retiringNode) == AccessibilityView.Raw));
            service.Show(ToastKind.Success, "退出期间的新提示");
            MotionCheck(report, "ToastCapacityIncludesRetiringLayers", host.PresentedCount <= 3 && host.GetPresentedNode(actionable) is null &&
                service.Items.Contains(persistent));
            service.Invoke(actionable);
            MotionCheck(report, "ToastStaleActionCannotRepeat", actions == 1);
            service.Show(ToastKind.Info, "容量驱逐检查");
            MotionCheck(report, "ToastCapacityPreservesPersistentError", service.Items.Count == 3 && host.PresentedCount <= 3 && service.Items.Contains(persistent));
            foreach (var item in service.Items.ToArray()) service.Dismiss(item);
            await host.PendingTransition.WaitAsync(token);
            service.Show(ToastKind.Error, "错误不会自动关闭");
            persistent = service.Items[^1];
            service.Show(ToastKind.Info, "悬停暂停，离开后继续驻留");
            var resident = service.Items[^1];
            await host.PendingTransition.WaitAsync(token);
            await ClickFreeHoverAsync(input, host.GetPresentedNode(resident)!, token);
            await Task.Delay(TimeSpan.FromMilliseconds(3150), token);
            MotionCheck(report, "ToastHoverAndPersistentErrorSurviveResidence", service.Items.Contains(resident) && service.Items.Contains(persistent));
            await input.MoveAsync(window.Shell.FindName("MinimizeButton").As<FrameworkElement>(), new Point(8, 8), token);
            await MotionUntilAsync(() => !service.Items.Contains(resident), token, seconds: 4);
            await host.PendingTransition.WaitAsync(token);
            MotionCheck(report, "ToastResidenceResumesAndErrorRemains", service.Items.Contains(persistent) && host.GetPresentedNode(resident) is null);
            host.Dispose();
            service.Show(ToastKind.Info, "释放后不会重建呈现树");
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "ToastDisposedHostDoesNotReattach", host.PresentedCount == 0 && host.ExitingCount == 0 && host.PendingTransition.IsCompleted);
        }
        finally { overlay.Children.Remove(host); }
    }

    private static Task ClickFreeHoverAsync(UiInputProbe input, FrameworkElement target, CancellationToken token) =>
        input.MoveAsync(target, new Point(Math.Min(24, target.ActualWidth / 2), target.ActualHeight / 2), token);

    private static async Task RunHeroMotionAsync(MainWindow window, UiInputProbe input, MotionReport report, CancellationToken token)
    {
        report.Stage = "HeroControlledImages";
        var services = window.Services;
        var navigation = services.GetRequiredService<Navigator>();
        var transitions = services.GetRequiredService<BrowseTransitionCoordinator>();
        var backdrop = window.Shell.FindName("HeroBackdrop").As<HeroBackdropPresenter>();
        using var query = services.GetRequiredService<ILibraryService>().ObserveHero(token);
        await query.RefreshAsync(token);
        var items = query.Current.Take(3).ToArray();
        var originalSlides = query.Current.Select(item => new HeroSlideViewModel(item)).ToArray();
        MotionCheck(report, "HeroFixtureHasDistinctArtwork", items.Length == 3 &&
            items.Select(ImagePicker.Backdrop).Distinct().Count() == 3 && items.All(item => ImagePicker.Backdrop(item) is not null));
        var slides = items.Select(item => new HeroSlideViewModel(item with
        {
            Images = item.Images.Where(image => image.Kind != ImageKind.Logo)
                .Append(new ImageRef(item.Id, ImageKind.Logo, "motion-logo")).ToImmutableArray(),
        })).ToArray();
        navigation.Navigate(Route.Settings);
        await window.Shell.PageHost.PendingTransition.WaitAsync(token);
        using var images = new MotionImageScope(services.GetRequiredService<IImageService>());
        images.Source.Hold(slides[0].Logo!);
        HomePage? home = null;
        try
        {
            navigation.Navigate(Route.Home);
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            home = window.Shell.PageHost.CurrentPage.As<HomePage>();
            await home.PendingPresentation.WaitAsync(token);
            var hero = home.Carousel;
            hero.SetSlides(slides);
            await SelectHeroAsync(hero, 0, token);
            await SettleHeroAsync(hero, backdrop, token);
            var foreground = DisplayedHeroPanel(hero);
            // 窗口失活时 Hero 不会提交新请求，仍显示带 Logo 的原推荐；这几项用来区分它和真实的提交顺序错误。
            report.Measurements["HeroCommitWindowActive"] = services.GetRequiredService<WindowContext>().IsActive ? 1 : 0;
            report.Measurements["HeroCommitDisplayedIsFixture"] = hero.DisplayedSlide?.HasSameContent(slides[0]) == true ? 1 : 0;
            report.Measurements["HeroCommitRequestPending"] = hero.IsRequestPending ? 1 : 0;
            MotionCheck(report, "HeroCommitsBeforeDelayedLogo", hero.DisplayedSlide?.Id == slides[0].Id &&
                backdrop.DisplayedSource == slides[0].Backdrop && backdrop.DisplayedSurface is not null &&
                foreground.FindName("TitleText").As<TextBlock>().Visibility == Visibility.Visible &&
                HeroCueMatches(hero, 0));
            var firstSurface = backdrop.DisplayedSurface;
            var firstFetches = backdrop.FetchStartedCount;
            images.Source.Release(slides[0].Logo!);
            await MotionUntilAsync(() => foreground.FindName("LogoImage").As<Image>().Source is not null, token);
            MotionCheck(report, "LateLogoDoesNotRestartForeground", hero.PendingForeground.IsCompleted &&
                ReferenceEquals(firstSurface, backdrop.DisplayedSurface) && backdrop.FetchStartedCount == firstFetches);
            var sameTransition = hero.PendingTransition;
            await SelectHeroAsync(hero, 0, token);
            MotionCheck(report, "RepeatedHeroDotIsStable", ReferenceEquals(sameTransition, hero.PendingTransition) &&
                ReferenceEquals(firstSurface, backdrop.DisplayedSurface));

            images.Source.Hold(slides[1].Backdrop!);
            images.Source.Hold(slides[1].Logo!);
            await SelectHeroAsync(hero, 1, token);
            await MotionUntilAsync(() => images.Source.Requested(slides[1].Backdrop!), token);
            MotionCheck(report, "SlowHeroKeepsWholeCommittedItem", hero.DisplayedSlide?.Id == slides[0].Id &&
                hero.RequestedSlide?.Id == slides[1].Id && backdrop.DisplayedSource == slides[0].Backdrop && HeroCueMatches(hero, 0));
            var beforeDetailFetches = backdrop.FetchStartedCount;
            var beforeDetailDecodes = backdrop.DecodeStartedCount;
            InvokeMotionButton(hero.FindName("Root").As<Button>());
            await MotionUntilAsync(() => navigation.Current.Route.Kind == PageKind.Detail, token);
            MotionCheck(report, "PendingHeroCannotBecomeClickTarget", navigation.Current.Route.Parameter == slides[0].Id);
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            await MotionUntilAsync(() => window.Shell.PageHost.CurrentPage is DetailPage { ViewModel.HasContent: true }, token);
            await transitions.PendingBackdrop.WaitAsync(token);
            MotionCheck(report, "HeroDetailReusesActualSurface", ReferenceEquals(firstSurface, backdrop.DisplayedSurface) &&
                backdrop.FetchStartedCount == beforeDetailFetches && backdrop.DecodeStartedCount == beforeDetailDecodes);
            var detailFetches = backdrop.FetchStartedCount;
            var detailDecodes = backdrop.DecodeStartedCount;
            navigation.GoBack();
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            await SettleHeroAsync(hero, backdrop, token);
            MotionCheck(report, "HeroBackReusesSurfaceAndRecommendation", hero.DisplayedSlide?.Id == slides[0].Id &&
                ReferenceEquals(firstSurface, backdrop.DisplayedSurface) && backdrop.FetchStartedCount == detailFetches &&
                backdrop.DecodeStartedCount == detailDecodes);
            hero.SetSlides(slides);
            await SelectHeroAsync(hero, 1, token);
            images.Source.Hold(slides[2].Backdrop!);
            images.Source.Hold(slides[2].Logo!);
            await SelectHeroAsync(hero, 2, token);
            MotionCheck(report, "HeroLatestRequestStillKeepsOldCommit", hero.DisplayedSlide?.Id == slides[0].Id &&
                hero.RequestedSlide?.Id == slides[2].Id && backdrop.PresentedSurfaceCount <= 2 && backdrop.InFlightDecodeCount <= 1);
            images.Source.Release(slides[1].Backdrop!);
            images.Source.Release(slides[2].Backdrop!);
            await SettleHeroAsync(hero, backdrop, token);
            MotionCheck(report, "HeroLatestImageTextDotsCommitTogether", hero.DisplayedSlide?.Id == slides[2].Id &&
                backdrop.DisplayedSource == slides[2].Backdrop && HeroCueMatches(hero, 2) &&
                backdrop.PresentedSurfaceCount <= 2 && hero.PresentedInfoCount <= 2);
            images.Source.Release(slides[1].Logo!);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "SupersededLogoCannotFillNewSlide", DisplayedHeroPanel(hero).FindName("LogoImage").As<Image>().Source is null &&
                hero.DisplayedSlide?.Id == slides[2].Id);
            images.Source.Release(slides[2].Logo!);
            await MotionUntilAsync(() => DisplayedHeroPanel(hero).FindName("LogoImage").As<Image>().Source is not null, token);
            MotionCheck(report, "CurrentLateLogoDoesNotReplay", hero.PendingForeground.IsCompleted);

            var failedBackdrop = slides[1].Backdrop! with { Tag = "motion-failed" };
            var failedLogo = slides[1].Logo! with { Tag = "motion-failed-logo" };
            images.Source.Fail(failedBackdrop);
            images.Source.Fail(failedLogo);
            var altered = slides.ToArray();
            altered[1] = new HeroSlideViewModel(items[1] with { Images = [failedBackdrop, failedLogo] });
            var secondDot = hero.Dots.DotButton(1);
            hero.SetSlides(altered);
            MotionCheck(report, "HeroRefreshPreservesDotButtons", ReferenceEquals(secondDot, hero.Dots.DotButton(1)));
            await SelectHeroAsync(hero, 1, token);
            await SettleHeroAsync(hero, backdrop, token);
            MotionCheck(report, "FailedHeroUsesFallbackNotPreviousArtwork", hero.DisplayedSlide?.Id == slides[1].Id &&
                backdrop.DisplayedSurface is null && backdrop.PresentedSurfaceCount == 0 &&
                DisplayedHeroPanel(hero).FindName("TitleText").As<TextBlock>().Visibility == Visibility.Visible && HeroCueMatches(hero, 1));
            var leavingBackdrop = slides[0].Backdrop! with { Tag = "motion-leaving" };
            images.Source.Hold(leavingBackdrop);
            altered[0] = new HeroSlideViewModel(items[0] with { Images = [leavingBackdrop] });
            hero.SetSlides(altered);
            await SelectHeroAsync(hero, 0, token);
            await MotionUntilAsync(() => images.Source.Requested(leavingBackdrop), token);
            navigation.Navigate(Route.Settings);
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            images.Source.Release(leavingBackdrop);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, "LeavingHeroRejectsLateArtwork", backdrop.PresentedSurfaceCount == 0 && !hero.IsTimerRunning);
            hero.SetSlides(slides);
            navigation.Navigate(Route.Home);
            await window.Shell.PageHost.PendingTransition.WaitAsync(token);
            await SettleHeroAsync(hero, backdrop, token);
            await RunHeroTimerMotionAsync(window, home, input, report, token);
            hero.SetSlides([]);
            await hero.PendingTransition.WaitAsync(token);
            MotionCheck(report, "EmptyHeroStopsInputAndSurfaces", hero.DisplayedSlide is null && !hero.IsTimerRunning &&
                !hero.FindName("Root").As<Button>().IsHitTestVisible && backdrop.PresentedSurfaceCount == 0);
        }
        finally
        {
            navigation.Navigate(Route.Settings);
            await window.Shell.PageHost.PendingTransition.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
            home?.Carousel.SetSlides(originalSlides);
        }
    }

    private static async Task SelectHeroAsync(HeroCarousel hero, int index, CancellationToken token)
    {
        InvokeMotionButton(hero.Dots.DotButton(index));
        await AwaitNextRenderingAsync(token);
    }

    private static async Task SettleHeroAsync(HeroCarousel hero, HeroBackdropPresenter backdrop, CancellationToken token)
    {
        await hero.PendingTransition.WaitAsync(token);
        await hero.PendingForeground.WaitAsync(token);
        await backdrop.PendingTransition.WaitAsync(token);
        await AwaitNextRenderingAsync(token);
    }

    private static HeroInfoPanel DisplayedHeroPanel(HeroCarousel hero)
    {
        var first = hero.FindName("FirstInfo").As<HeroInfoPanel>();
        return AutomationProperties.GetAccessibilityView(first) == AccessibilityView.Content && first.Slide is not null
            ? first : hero.FindName("SecondInfo").As<HeroInfoPanel>();
    }

    private static bool HeroCueMatches(HeroCarousel hero, int index)
    {
        if (hero.DisplayedSlide is not { } slide || AutomationProperties.GetName(hero.FindName("Root").As<Button>()) != slide.Title ||
            DisplayedHeroPanel(hero).Slide?.Id != slide.Id) return false;
        return hero.Dots.ActiveIndex == index;
    }

    private static async Task RunHeroTimerMotionAsync(MainWindow window, HomePage home, UiInputProbe input, MotionReport report, CancellationToken token)
    {
        report.Stage = "HeroFullResidence";
        var hero = home.Carousel;
        var neutral = window.Shell.FindName("MinimizeButton").As<Button>();
        neutral.Focus(FocusState.Programmatic);
        await input.MoveAsync(neutral, new Point(8, 8), token);
        hero.SetVisibleFraction(0.1);
        MotionCheck(report, "HeroVisibilityPausesTimer", !hero.IsTimerRunning);
        hero.SetVisibleFraction(1);
        await input.MoveAsync(hero, new Point(24, 24), token);
        await MotionUntilAsync(() => !hero.IsTimerRunning, token);
        MotionCheck(report, "HeroHoverPausesTimer", !hero.IsTimerRunning);
        await input.MoveAsync(neutral, new Point(8, 8), token);
        hero.Dots.DotButton(0).Focus(FocusState.Programmatic);
        await AwaitNextRenderingAsync(token);
        MotionCheck(report, "HeroTitlebarFocusPausesTimer", !hero.IsTimerRunning);
        neutral.Focus(FocusState.Programmatic);
        await AwaitNextRenderingAsync(token);
        if (!Motion.AnimationsEnabled)
        {
            var before = hero.DisplayedSlide?.Id;
            var current = Enumerable.Range(0, hero.Count).Single(index => HeroCueMatches(hero, index));
            await SelectHeroAsync(hero, (current + 1) % hero.Count, token);
            await hero.PendingTransition.WaitAsync(token);
            MotionCheck(report, "ReducedMotionStopsAutomaticHero", !hero.IsTimerRunning && hero.DisplayedSlide?.Id != before);
            return;
        }
        await MotionUntilAsync(() => hero.IsTimerRunning, token);
        home.SetCovered(true);
        var pausedId = hero.DisplayedSlide?.Id;
        await Task.Delay(TimeSpan.FromMilliseconds(7100), token);
        MotionCheck(report, "CoveredHeroDoesNotAdvanceAfterSevenSeconds", !hero.IsTimerRunning && hero.DisplayedSlide?.Id == pausedId);
        var resumed = Stopwatch.StartNew();
        home.SetCovered(false);
        report.Stage = "HeroResumesAfterCover";
        try
        {
            await MotionUntilAsync(() => hero.DisplayedSlide?.Id != pausedId, token, seconds: 9);
        }
        finally
        {
            report.Measurements["HeroResumeWindowActive"] = window.Services.GetRequiredService<WindowContext>().IsActive ? 1 : 0;
            report.Measurements["HeroResumeTimerRunning"] = hero.IsTimerRunning ? 1 : 0;
            report.Measurements["HeroResumeRequestPending"] = hero.IsRequestPending ? 1 : 0;
            report.Measurements["HeroResumeForegroundPending"] = hero.PendingForeground.IsCompleted ? 0 : 1;
            report.Measurements["HeroResumeBackdropPending"] = window.Shell.FindName("HeroBackdrop").As<HeroBackdropPresenter>().IsTransitioning ? 1 : 0;
            report.Measurements["HeroResumeParentActive"] = Motion.IsActive(hero) ? 1 : 0;
            report.Measurements["HeroResumeParentSuppressed"] = Motion.IsEntranceSuppressed(hero) ? 1 : 0;
            report.Measurements["HeroResumeRootFocused"] = hero.FindName("Root").As<Button>().FocusState != FocusState.Unfocused ? 1 : 0;
            report.Measurements["HeroResumeDotsFocused"] = hero.Dots.HasFocusedButton ? 1 : 0;
            report.Measurements["HeroResumeRequestedChanged"] = hero.RequestedSlide?.Id != pausedId ? 1 : 0;
        }
        MotionCheck(report, "HeroResumeReceivesFullSevenSeconds", resumed.Elapsed >= TimeSpan.FromSeconds(7));
        await hero.PendingTransition.WaitAsync(token);
    }

    /// <summary>A scoped diagnostic binding; the application's loader/cache is restored unchanged.</summary>
    private sealed class MotionImageScope : IDisposable
    {
        private readonly ImageLoader? previous = ImageLoader.Current;
        internal MotionImageScope(IImageService images)
        {
            Source = new ControlledMotionImages(images);
            Loader = ImageLoader.Current = new ImageLoader(Source);
        }
        internal ControlledMotionImages Source { get; }
        internal ImageLoader Loader { get; }
        public void Dispose()
        {
            Loader.Dispose();
            Source.ReleaseAll();
            ImageLoader.Current = previous;
        }
    }

    private sealed class ControlledMotionImages(IImageService inner) : IImageService
    {
        private readonly Dictionary<ImageRef, TaskCompletionSource> gates = [];
        private readonly HashSet<ImageRef> failures = [];
        private readonly HashSet<ImageRef> requested = [];
        internal void Hold(ImageRef image) => gates[image] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Fail(ImageRef image) => failures.Add(image);
        internal bool Requested(ImageRef image) => requested.Contains(image);
        internal void Release(ImageRef image) { if (gates.TryGetValue(image, out var gate)) gate.TrySetResult(); }
        internal void ReleaseAll() { foreach (var gate in gates.Values) gate.TrySetResult(); }
        public async Task<ReadOnlyMemory<byte>> FetchAsync(ImageRef image, int pixelWidth, ImagePriority priority = ImagePriority.Visible,
            CancellationToken cancellationToken = default)
        {
            requested.Add(image);
            if (gates.TryGetValue(image, out var gate)) await gate.Task.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (failures.Contains(image))
                throw new AppException(new AppError(AppErrorKind.Contract, ErrorCodes.ImageNotFound, "诊断图片不存在。", false));
            // Synthetic logos use actual decodable BMP bytes from the same local demo artwork.
            return await inner.FetchAsync(image.Kind == ImageKind.Logo ? image with { Kind = ImageKind.Backdrop } : image,
                pixelWidth, priority, cancellationToken);
        }
    }
}
