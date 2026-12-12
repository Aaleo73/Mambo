using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Mambo.App.Views;

public sealed partial class PlayerOverlay
{
    private const double MenuGap = 8;
    private const double MenuEdgePadding = 12;

    private Button? openMenuButton;
    private FrameworkElement? openMenuContent;
    private FrameworkElement? retiringMenuContent;
    private bool restoreMenuButtonFocus;
    private Control? shortcutsReturnFocus;
    private UIElement? menuEventRoot;
    private PointerEventHandler? menuOutsidePress;
    private MenuTransition? menuTransition;

    private MenuTransition EnsureMenuTransition()
    {
        if (menuTransition is null)
        {
            menuTransition = new MenuTransition(MenuHost, travel: 6, scaleX: 0.98f, scaleY: 0.96f);
            menuTransition.Collapsed += OnMenuCollapsed;
        }
        return menuTransition;
    }

    private void OnMenuButtonClick(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, openMenuButton)) HideMenus();
        else if (sender is Button button) ShowMenu(button);
    }

    private bool IsMenuButton(DependencyObject source) => IsWithin(source, VideoQualityButton) || IsWithin(source, RateButton) ||
        IsWithin(source, BulletChatButton) || IsWithin(source, SubtitlesButton) || IsWithin(source, AudioButton) || IsWithin(source, ShortcutsButton);

    private void ShowMenu(Button button)
    {
        if (disposed || presentationFrozen || closing || transitionActive || !IsLoaded || !button.IsEnabled || ReferenceEquals(openMenuButton, button)) return;
        HideMenus(restoreFocus: false, animate: false);
        CompleteRetiringMenu();
        CloseVolume();
        CancelSurfaceInput();
        Activity();
        FrameworkElement content;
        if (ReferenceEquals(button, VideoQualityButton)) { RefreshVideoQualityMenu(); content = VideoQualityPanel; }
        else if (ReferenceEquals(button, RateButton)) { RefreshRateMenu(); content = RatePanel; }
        else if (ReferenceEquals(button, SubtitlesButton))
        {
            SubtitlesPanel.EnableSubtitleControls(session);
            RefreshSubtitlesMenu();
            content = SubtitlesPanel;
        }
        else if (ReferenceEquals(button, AudioButton)) { RefreshAudioMenu(); content = AudioPanel; }
        else if (ReferenceEquals(button, ShortcutsButton))
        {
            ShortcutRows.ItemsSource ??= PlayerShortcuts.All;
            shortcutsReturnFocus = FocusManager.GetFocusedElement(XamlRoot) as Control;
            content = ShortcutsPanel;
        }
        else
        {
            BulletChatPanel.ViewModel?.Refresh();
            content = BulletChatPanel;
        }

        openMenuButton = button;
        openMenuContent = content;
        restoreMenuButtonFocus = button.FocusState == FocusState.Keyboard;
        button.Background = XamlResources.Brush(Application.Current.Resources, "PlayerHoverBrush");
        if (XamlRoot?.Content is UIElement root)
        {
            menuEventRoot = root;
            menuOutsidePress ??= new PointerEventHandler(OnMenuOutsidePress);
            root.AddHandler(PointerPressedEvent, menuOutsidePress, true);
        }
        var transition = EnsureMenuTransition();
        content.Visibility = Visibility.Visible;
        MenuHost.Visibility = Visibility.Visible;
        MenuHost.IsHitTestVisible = true;
        var (width, height) = PositionMenu();
        _ = transition.OpenAsync(width, height, opensUp: true, CanAnimate);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(openMenuContent, content)) return;
            MenuHost.UpdateLayout();
            if (ReferenceEquals(content, ShortcutsPanel))
            {
                ShortcutsPanel.ChangeView(null, 0, null, disableAnimation: true);
                ShortcutsPanel.Focus(FocusState.Programmatic);
                return;
            }
            if (content is PlayerChoicePanel choices) choices.ResetScroll();
            var focusRoot = content.FindName("GroupList") as DependencyObject ?? content;
            if (restoreMenuButtonFocus && button.FocusState != FocusState.Unfocused && FocusManager.FindFirstFocusableElement(focusRoot) is Control first)
                first.Focus(FocusState.Programmatic);
        });
    }

    private void HideMenus(bool restoreFocus = true, bool animate = true)
    {
        if (openMenuContent is not { } content)
        {
            if (!animate) SettleMenuReveal();
            return;
        }
        var button = openMenuButton;
        var previousFocus = shortcutsReturnFocus;
        shortcutsReturnFocus = null;
        var hadFocus = XamlRoot is { } root && IsWithin(FocusManager.GetFocusedElement(root) as DependencyObject, content);
        openMenuButton = null;
        openMenuContent = null;
        button?.ClearValue(Button.BackgroundProperty);
        if (menuEventRoot is { } eventRoot)
        {
            eventRoot.RemoveHandler(PointerPressedEvent, menuOutsidePress!);
            menuEventRoot = null;
        }
        if (ReferenceEquals(content, SubtitlesPanel)) SubtitlesPanel.CloseFontDropdown(restoreFocus: false);
        MenuHost.IsHitTestVisible = false;
        if (hadFocus && IsLoaded && !closing && !presentationFrozen && !disposed && !transitionActive)
        {
            if (restoreFocus && restoreMenuButtonFocus && button is { IsEnabled: true }) button.Focus(FocusState.Keyboard);
            else if (!restoreFocus || previousFocus is null || previousFocus.XamlRoot != XamlRoot || !previousFocus.Focus(FocusState.Programmatic))
                Focus(FocusState.Programmatic);
        }

        retiringMenuContent = content;
        lastActivity = Environment.TickCount64;
        var shouldAnimate = animate && CanAnimate && !closing && !presentationFrozen && !disposed && !transitionActive && IsLoaded;
        if (shouldAnimate && menuTransition is not null)
        {
            _ = menuTransition.CloseAsync(animate: true);
        }
        else
        {
            menuTransition?.Settle(visible: false);
            CompleteRetiringMenu();
            MenuHost.Visibility = Visibility.Collapsed;
        }
    }

    private void OnMenuCollapsed()
    {
        if (openMenuContent is not null) return;
        CompleteRetiringMenu();
    }

    private void CompleteRetiringMenu()
    {
        if (retiringMenuContent is not { } content) return;
        retiringMenuContent = null;
        content.Visibility = Visibility.Collapsed;
        // Choice rows carry session actions. Release them when their menu closes.
        if (content is PlayerChoicePanel choices) choices.Clear();
        else if (ReferenceEquals(content, BulletChatPanel)) BulletChatPanel.ViewModel?.Close();
    }

    private void OnMenuOutsidePress(object sender, PointerRoutedEventArgs args)
    {
        if (openMenuButton is not { } button || args.OriginalSource is not DependencyObject source ||
            IsWithin(source, MenuHost) || IsWithin(source, button)) return;
        if (IsWithin(source, InputSurface)) ignoreTapUntil = Environment.TickCount64 + 300;
        HideMenus(restoreFocus: false);
    }

    private void OnMenuLayoutChanged(object sender, SizeChangedEventArgs args)
    {
        if (HasOpenMenu) PositionMenu();
    }

    private (double Width, double Height) PositionMenu()
    {
        if (openMenuButton is not { } button || openMenuContent is not { } content || MenuCanvas.ActualWidth <= 0 || button.ActualWidth <= 0)
            return (0, 0);
        var anchor = button.TransformToVisual(MenuCanvas).TransformPoint(default);
        var width = content.Width;
        var cardWidth = width + 2;
        var maxLeft = Math.Max(MenuEdgePadding, MenuCanvas.ActualWidth - cardWidth - MenuEdgePadding);
        var left = Math.Clamp(anchor.X + (button.ActualWidth - cardWidth) / 2, MenuEdgePadding, maxLeft);
        var maxHeight = Math.Max(1, anchor.Y - MenuGap - MenuEdgePadding);
        MenuHost.Width = cardWidth;
        MenuContent.Width = width;
        MenuContent.MaxHeight = Math.Max(1, maxHeight - 2);
        MenuCard.Measure(new Size(cardWidth, maxHeight));
        var cardHeight = MenuCard.DesiredSize.Height;
        var top = Math.Max(MenuEdgePadding, anchor.Y - cardHeight - MenuGap);
        Canvas.SetLeft(MenuHost, left);
        Canvas.SetTop(MenuHost, top);
        return (cardWidth, cardHeight);
    }

    private void SettleMenuReveal()
    {
        menuTransition?.Settle();
        if (openMenuContent is null) CompleteRetiringMenu();
    }

    private void DisposeMenuTransition()
    {
        HideMenus(restoreFocus: false, animate: false);
        if (menuTransition is not null)
        {
            menuTransition.Collapsed -= OnMenuCollapsed;
            menuTransition.Dispose();
            menuTransition = null;
        }
    }
}
