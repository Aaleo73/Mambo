using System.Text.Json;
using Mambo.App.Shell;
using Mambo.App.Views;
using Mambo.App.Views.Controls;
using Mambo.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinRT;

namespace Mambo.App.Debug;

internal static partial class UiLabSmoke
{
    private static async Task RunSettingsChoicesOnlyAsync(MainWindow window, string reportPath, CancellationToken token)
    {
        var report = new MotionReport();
        var path = Path.GetFullPath(reportPath);
        var directory = Path.GetDirectoryName(path)!;
        try
        {
            await WaitAsync(() => window.Shell.IsLoaded && window.Shell.ActualWidth > 0, token);
            await RunSettingsChoicesAsync(window, report, directory, token);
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

    private static async Task RunSettingsChoicesAsync(MainWindow window, MotionReport report, string directory, CancellationToken token)
    {
        var services = window.Services;
        var settings = services.GetRequiredService<ISettingsService>();
        var navigation = services.GetRequiredService<Navigator>();
        navigation.Navigate(Route.Settings);
        await window.Shell.PageHost.PendingTransition.WaitAsync(token);
        var page = window.Shell.PageHost.CurrentPage.As<SettingsPage>();
        var scroller = page.FindName("Scroller").As<ScrollViewer>();
        await SetThemeAsync(SettingsThemeMode.Light, ElementTheme.Light);

        await VerifyAsync("HdrChoice", "hdr", 3, "关闭", () => settings.Current.HdrMode == HdrMode.Off && page.ViewModel.Hdr == HdrMode.Off);
        await VerifyAsync("DecodingButton", "decoding", 2, "软解", () => settings.Current.HardwareDecoding == HardwareDecodingMode.Off && !page.ViewModel.HardwareDecoding);
        await VerifyAsync("AudioLanguageChoice", "audio-language", 9, "中文", () => settings.Current.PreferredAudioLanguage == "zh" && page.ViewModel.PreferredAudioLanguage == "zh");
        await VerifyAsync("SubtitleLanguageChoice", "subtitle-language", 10, "日语", () => settings.Current.PreferredSubtitleLanguage == "ja" && page.ViewModel.PreferredSubtitleLanguage == "ja");

        await SetThemeAsync(SettingsThemeMode.Dark, ElementTheme.Dark);
        var audio = page.FindName("AudioLanguageChoice").As<AnchoredChoice>();
        var subtitle = page.FindName("SubtitleLanguageChoice").As<AnchoredChoice>();
        await OpenAsync(audio);
        await OpenAsync(subtitle);
        MotionCheck(report, "OnlyOneSettingsChoiceOpens", !audio.IsOpen && subtitle.IsOpen);
        await ShotAsync(window, directory, "settings-subtitle-language-dark", new UiLabReport(), token);
        await CloseAsync(subtitle);

        // 限制测试视口高度，让长菜单从同一表头向上展开。
        var oldHeight = scroller.Height;
        var top = subtitle.Trigger.TransformToVisual(scroller).TransformPoint(default).Y;
        scroller.Height = top + subtitle.ActualHeight + 48;
        await AwaitNextRenderingAsync(token);
        await OpenAsync(subtitle);
        var first = subtitle.FindName("Options").As<StackPanel>().Children[0].As<Button>();
        var firstTop = first.TransformToVisual(page).TransformPoint(default).Y;
        var triggerTop = subtitle.Trigger.TransformToVisual(page).TransformPoint(default).Y;
        MotionCheck(report, "SettingsChoiceOpensUpAtViewportEdge", firstTop < triggerTop && CanHit(first));
        await CloseAsync(subtitle);
        MotionCheck(report, "UpwardSettingsChoiceRestoresTrigger", CanHit(subtitle.Trigger) &&
            Math.Abs(subtitle.Trigger.TransformToVisual(page).TransformPoint(default).Y - triggerTop) < 0.5);
        scroller.Height = oldHeight;
        await AwaitNextRenderingAsync(token);

        await OpenAsync(subtitle);
        navigation.Navigate(Route.Home);
        await window.Shell.PageHost.PendingTransition.WaitAsync(token);
        MotionCheck(report, "SettingsChoiceClosesWhenLeaving", !subtitle.IsOpen);

        // 回归：注销进入引导登录页后，反复在引导页与设置页之间切换并快速连切，确认页面缓存复用与呈现不卡死。
        report.Stage = "OnboardingSwitchLogout";
        navigation.Navigate(Route.Settings);
        await window.Shell.PageHost.PendingTransition.WaitAsync(token);
        await services.GetRequiredService<ISessionService>().LogoutAsync(token);
        await MotionUntilAsync(() => window.Shell.ViewModel.State == SessionState.LoggedOut, token);
        await window.Shell.PageHost.PendingTransition.WaitAsync(token);
        await AwaitNextRenderingAsync(token);

        var homeBtn = window.Shell.Sidebar.FindName("HomeItem").As<RadioButton>();
        var settingsBtn = window.Shell.Sidebar.FindName("SettingsItem").As<RadioButton>();

        for (var round = 1; round <= 4; round++)
        {
            report.Stage = $"OnboardingRound{round}_ToHome";
            homeBtn.IsChecked = true;
            await window.Shell.PageHost.PendingTransition.WaitAsync(TimeSpan.FromSeconds(4), token);
            await AwaitNextRenderingAsync(token);
            var homePage = window.Shell.PageHost.CurrentPage.As<HomePage>();
            var onbBtn = homePage.FindName("OnboardingButton").As<Button>();
            MotionCheck(report, $"Round{round}_HomeOnboardingHittable",
                ReferenceEquals(window.Shell.PageHost.PresentedPage, homePage) &&
                homePage.FindName("Onboarding").As<Grid>().Visibility == Visibility.Visible && CanHit(onbBtn) &&
                !window.Shell.PageHost.IsTransitioning && homeBtn.IsChecked == true && settingsBtn.IsChecked == false);

            report.Stage = $"OnboardingRound{round}_ClickOnboardingToSettings";
            InvokeMotionButton(onbBtn);
            await window.Shell.PageHost.PendingTransition.WaitAsync(TimeSpan.FromSeconds(4), token);
            await AwaitNextRenderingAsync(token);
            var settingsPage = window.Shell.PageHost.CurrentPage.As<SettingsPage>();
            MotionCheck(report, $"Round{round}_SettingsAfterOnboarding",
                ReferenceEquals(window.Shell.PageHost.PresentedPage, settingsPage) &&
                settingsPage.IsLoaded && settingsPage.ViewModel.IsLoggedOut && !window.Shell.PageHost.IsTransitioning &&
                settingsBtn.IsChecked == true && homeBtn.IsChecked == false);
        }

        // 快速连切
        report.Stage = "OnboardingRapidToggle";
        homeBtn.IsChecked = true;
        await Task.Delay(50, token);
        settingsBtn.IsChecked = true;
        await Task.Delay(50, token);
        homeBtn.IsChecked = true;
        await window.Shell.PageHost.PendingTransition.WaitAsync(TimeSpan.FromSeconds(4), token);
        await AwaitNextRenderingAsync(token);
        var finalHome = window.Shell.PageHost.CurrentPage.As<HomePage>();
        MotionCheck(report, "RapidToggleSettlesOnOnboarding",
            ReferenceEquals(window.Shell.PageHost.PresentedPage, finalHome) &&
            CanHit(finalHome.FindName("OnboardingButton").As<Button>()) && !window.Shell.PageHost.IsTransitioning);

        async Task VerifyAsync(string name, string imageName, int count, string selectedLabel, Func<bool> isSaved)
        {
            report.Stage = name;
            var choice = page.FindName(name).As<AnchoredChoice>();
            var viewportPosition = choice.Trigger.TransformToVisual(scroller).TransformPoint(default);
            var targetOffset = Math.Clamp(scroller.VerticalOffset + viewportPosition.Y - scroller.ViewportHeight * 0.3, 0, scroller.ScrollableHeight);
            if (scroller.ChangeView(null, targetOffset, null, disableAnimation: true))
                await MotionUntilAsync(() => Math.Abs(scroller.VerticalOffset - targetOffset) < 1, token);
            await AwaitNextRenderingAsync(token);
            var origin = choice.Trigger.TransformToVisual(page).TransformPoint(default);
            var scrollOffset = scroller.VerticalOffset;
            await OpenAsync(choice);
            var options = choice.FindName("Options").As<StackPanel>().Children.OfType<Button>().ToArray();
            MotionCheck(report, name + "KeepsTriggerAndPageInPlace", options.Length == count && RemainsInPlace());
            MotionCheck(report, name + "ExposesOptionInWindow", CanHit(options[0]));
            await ShotAsync(window, directory, $"settings-{imageName}-light", new UiLabReport(), token);

            var option = options.Single(button => MotionDescendants<TextBlock>(button).Any(text => text.Text == selectedLabel));
            InvokeMotionButton(option);
            await MotionUntilAsync(() => !choice.IsOpen && isSaved(), token);
            await choice.PendingTransition.WaitAsync(token);
            await AwaitNextRenderingAsync(token);
            MotionCheck(report, name + "UpdatesAndCloses", !choice.IsOpen && isSaved() && RemainsInPlace() && CanHit(choice.Trigger) &&
                MotionDescendants<TextBlock>(choice.Trigger).Any(text => text.Text == selectedLabel));

            bool RemainsInPlace()
            {
                var position = choice.Trigger.TransformToVisual(page).TransformPoint(default);
                return Math.Abs(origin.X - position.X) < 0.5 && Math.Abs(origin.Y - position.Y) < 0.5 &&
                    Math.Abs(scroller.VerticalOffset - scrollOffset) < 0.5;
            }
        }

        bool CanHit(FrameworkElement target)
        {
            var center = target.TransformToVisual(null).TransformPoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
            return VisualTreeHelper.FindElementsInHostCoordinates(center, window.Shell)
                .Any(element => PageInputScope.Contains(target, element));
        }

        async Task OpenAsync(AnchoredChoice choice)
        {
            InvokeMotionButton(choice.Trigger);
            await MotionUntilAsync(() => choice.IsOpen, token);
            await choice.PendingTransition.WaitAsync(token);
            await AwaitNextRenderingAsync(token);
        }

        async Task CloseAsync(AnchoredChoice choice)
        {
            InvokeMotionButton(choice.Trigger);
            await MotionUntilAsync(() => !choice.IsOpen, token);
            await choice.PendingTransition.WaitAsync(token);
            await AwaitNextRenderingAsync(token);
        }

        async Task SetThemeAsync(SettingsThemeMode mode, ElementTheme theme)
        {
            await settings.UpdateAsync(value => value with { ThemeMode = mode }, token);
            await MotionUntilAsync(() => page.ActualTheme == theme, token);
            await AwaitNextRenderingAsync(token);
        }
    }
}
