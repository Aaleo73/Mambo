using System.Runtime.ExceptionServices;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace Mambo.App.Views.Controls;

public sealed partial class AnchoredChoice : UserControl, IMotionParticipant, IDisposable
{
    private const double MenuGap = 6;
    private const double ViewportMargin = 10;
    private const double OptionSpacing = 2;
    private const double MenuVerticalChrome = 10; // Border 1+1, Padding 4+4

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(AnchoredChoice),
        new PropertyMetadata("", (sender, _) => ((AnchoredChoice)sender).UpdateLabel()));
    public static readonly DependencyProperty AccessibleLabelProperty = DependencyProperty.Register(nameof(AccessibleLabel), typeof(string), typeof(AnchoredChoice),
        new PropertyMetadata("", (sender, _) => ((AnchoredChoice)sender).UpdateLabel()));
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable<string>), typeof(AnchoredChoice),
        new PropertyMetadata(null, (sender, _) => ((AnchoredChoice)sender).InvalidateOptions()));
    public static readonly DependencyProperty MenuBackgroundProperty = DependencyProperty.Register(nameof(MenuBackground), typeof(Brush), typeof(AnchoredChoice),
        new PropertyMetadata(null, (sender, _) => ((AnchoredChoice)sender).ApplyMenuChrome()));
    public static readonly DependencyProperty MenuBorderBrushProperty = DependencyProperty.Register(nameof(MenuBorderBrush), typeof(Brush), typeof(AnchoredChoice),
        new PropertyMetadata(null, (sender, _) => ((AnchoredChoice)sender).ApplyMenuChrome()));

    private static readonly Dictionary<UIElement, AnchoredChoice> OpenChoices = [];
    private readonly List<(UIElement Element, object Value)> raisedElements = [];
    private readonly List<(Button Button, LineIcon Check, TextBlock Text, string Label)> optionButtons = [];
    private readonly PageInputScope menuInput;
    private readonly MenuTransition menuTransition;
    private readonly PointerEventHandler outsidePress;
    private readonly KeyEventHandler previewKey;
    private (string Label, Func<Task> Select)[] configuredOptions = [];
    private UIElement? eventRoot;
    private XamlRoot? xamlRoot;
    private FrameworkElement? viewport;
    private bool optionsDirty = true;
    private bool disposed;

    public AnchoredChoice()
    {
        InitializeComponent();
        menuInput = new PageInputScope(MenuHost, ExceptionDispatchInfo.Throw);
        menuInput.SetEnabled(false);
        menuTransition = new MenuTransition(MenuHost);
        menuTransition.Collapsed += OnMenuCollapsed;
        outsidePress = OnOutsidePress;
        previewKey = OnPreviewKey;
        SizeChanged += OnSizeChanged;
        Unloaded += (_, _) => Close(restoreFocus: false, animate: false);
        IsEnabledChanged += (_, _) =>
        {
            if (!IsEnabled) Close(restoreFocus: false, animate: false);
        };
        UpdateLabel();
        ApplyMenuChrome();
    }

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string AccessibleLabel { get => (string)GetValue(AccessibleLabelProperty); set => SetValue(AccessibleLabelProperty, value); }
    public IEnumerable<string>? ItemsSource { get => (IEnumerable<string>?)GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public Brush? MenuBackground { get => (Brush?)GetValue(MenuBackgroundProperty); set => SetValue(MenuBackgroundProperty, value); }
    public Brush? MenuBorderBrush { get => (Brush?)GetValue(MenuBorderBrushProperty); set => SetValue(MenuBorderBrushProperty, value); }
    public double MaxMenuHeight { get; set; } = 380;
    internal Button Trigger => ChoiceTrigger;
    internal bool IsOpen { get; private set; }
    internal Task PendingTransition => menuTransition.PendingTransition;

    internal void SetOptions(params (string Label, Func<Task> Select)[] options)
    {
        configuredOptions = options;
        InvalidateOptions();
    }

    private void ApplyMenuChrome()
    {
        if (MenuCard is null) return;
        if (MenuBackground is { } background) MenuCard.Background = background;
        if (MenuBorderBrush is { } border) MenuCard.BorderBrush = border;
    }

    private void InvalidateOptions()
    {
        optionsDirty = true;
        if (IsOpen) Close(restoreFocus: true, animate: false);
    }

    private void UpdateLabel()
    {
        if (ChoiceLabel is null) return;
        ChoiceLabel.Text = Label;
        AutomationProperties.SetName(ChoiceTrigger, string.IsNullOrEmpty(AccessibleLabel) ? Label : $"{AccessibleLabel}：{Label}");
        var resources = Application.Current.Resources;
        var regularFont = XamlResources.FontFamily(resources, "MiSansRegularFontFamily");
        var mediumFont = XamlResources.FontFamily(resources, "MiSansMediumFontFamily");
        foreach (var (button, check, text, option) in optionButtons)
        {
            var selected = string.Equals(option, Label, StringComparison.OrdinalIgnoreCase);
            check.Opacity = selected ? 1 : 0;
            text.FontFamily = selected ? mediumFont : regularFont;
            text.FontWeight = selected ? FontWeights.Medium : FontWeights.Normal;
            AutomationProperties.SetName(button, selected ? $"{option}，当前选项" : option);
        }
    }

    private void EnsureOptions()
    {
        if (!optionsDirty) return;
        optionsDirty = false;
        Options.Children.Clear();
        optionButtons.Clear();
        if (ItemsSource is { } items)
        {
            foreach (var label in items) AddOption(label, null);
        }
        else
        {
            foreach (var (label, select) in configuredOptions) AddOption(label, select);
        }
        UpdateLabel();
    }

    private void AddOption(string label, Func<Task>? select)
    {
        var resources = Application.Current.Resources;
        var check = new LineIcon { Glyph = (string)resources["IconCheck"], Width = 14, Height = 14, StrokeWidth = 2 };
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(text, 1);
        row.Children.Add(check);
        row.Children.Add(text);
        var button = new Button
        {
            Style = XamlResources.Style(resources, "PopupItemButtonStyle"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = row,
        };
        button.Click += async (_, _) =>
        {
            if (!IsOpen) return;
            Close(restoreFocus: true);
            if (select is null) Label = label;
            else await select();
        };
        optionButtons.Add((button, check, text, label));
        Options.Children.Add(button);
    }

    private void OnTriggerClick(object sender, RoutedEventArgs args)
    {
        if (IsOpen) Close(restoreFocus: true);
        else Open();
    }

    private void OnTriggerKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (IsOpen || args.Key is not (VirtualKey.Down or VirtualKey.Up)) return;
        Open();
        args.Handled = IsOpen;
    }

    private void Open()
    {
        if (disposed || !IsLoaded || !IsEnabled || !Motion.IsActive(this) || XamlRoot is not { Content: UIElement root } currentRoot) return;
        EnsureOptions();
        if (optionButtons.Count == 0 || ActualWidth <= 0) return;

        if (OpenChoices.TryGetValue(root, out var previous) && !ReferenceEquals(previous, this))
            previous.Close(restoreFocus: false, animate: false);

        viewport = FindViewport();
        var viewportHeight = viewport?.ActualHeight ?? currentRoot.Size.Height;
        var anchor = TransformToVisual(viewport).TransformPoint(default);
        var above = Math.Max(0, anchor.Y - MenuGap - ViewportMargin);
        var below = Math.Max(0, viewportHeight - anchor.Y - ActualHeight - MenuGap - ViewportMargin);
        var rowHeight = (double)Application.Current.Resources["MenuItemHeight"];
        Options.Measure(new Windows.Foundation.Size(Math.Max(0, ActualWidth - 2), double.PositiveInfinity));
        var measuredHeight = Math.Ceiling(Options.DesiredSize.Height) + 2;
        var fallbackHeight = MenuVerticalChrome + rowHeight * optionButtons.Count + Math.Max(0, optionButtons.Count - 1) * OptionSpacing;
        var naturalHeight = Math.Max(measuredHeight, fallbackHeight);
        var requested = Math.Min(MaxMenuHeight, naturalHeight);
        var opensUp = below < requested && above > below;
        var menuHeight = Math.Min(requested, opensUp ? above : below);
        if (menuHeight < Math.Min(requested, rowHeight + MenuVerticalChrome)) { viewport = null; return; }

        IsOpen = true;
        xamlRoot = currentRoot;
        eventRoot = root;
        OpenChoices[root] = this;
        if (raisedElements.Count == 0) RaiseAboveSiblings();
        root.AddHandler(PointerPressedEvent, outsidePress, true);
        root.AddHandler(PreviewKeyDownEvent, previewKey, true);
        currentRoot.Changed += OnRootChanged;
        if (viewport is ScrollView page) page.ViewChanged += OnViewportChanged;
        else if (viewport is ScrollViewer panel) panel.ViewChanged += OnViewportChanged;

        MenuHost.Width = ActualWidth;
        MenuHost.Height = menuHeight;
        Canvas.SetLeft(MenuHost, 0);
        Canvas.SetTop(MenuHost, opensUp ? -(menuHeight + MenuGap) : ActualHeight + MenuGap);
        MenuScroller.ChangeView(null, 0, null, disableAnimation: true);
        VisualStateManager.GoToState(this, "MenuOpen", true);
        SetChevronRotation(180f, CanAnimate);
        menuInput.SetEnabled(true);
        _ = menuTransition.OpenAsync(ActualWidth, menuHeight, opensUp, CanAnimate);

        if (ChoiceTrigger.FocusState != FocusState.Unfocused)
        {
            MenuHost.UpdateLayout();
            var selected = optionButtons.FindIndex(option => string.Equals(option.Label, Label, StringComparison.OrdinalIgnoreCase));
            optionButtons[Math.Max(0, selected)].Button.Focus(FocusState.Programmatic);
        }
    }

    internal bool Close(bool restoreFocus, bool animate = true)
    {
        var wasOpen = IsOpen;
        if (!wasOpen && !menuTransition.IsRunning && MenuHost.Visibility != Visibility.Visible) return false;
        IsOpen = false;
        var returnFocus = restoreFocus && menuInput.CaptureFocus();
        menuInput.SetEnabled(false);
        if (returnFocus) ChoiceTrigger.Focus(FocusState.Programmatic);
        if (wasOpen && eventRoot is { } root)
        {
            root.RemoveHandler(PointerPressedEvent, outsidePress);
            root.RemoveHandler(PreviewKeyDownEvent, previewKey);
        }
        if (xamlRoot is { } currentRoot) currentRoot.Changed -= OnRootChanged;
        if (viewport is ScrollView page) page.ViewChanged -= OnViewportChanged;
        else if (viewport is ScrollViewer panel) panel.ViewChanged -= OnViewportChanged;
        VisualStateManager.GoToState(this, "MenuClosed", true);
        var useAnimation = animate && CanAnimate;
        SetChevronRotation(0f, useAnimation);
        _ = menuTransition.CloseAsync(useAnimation);
        return wasOpen;
    }

    private void OnMenuCollapsed()
    {
        if (IsOpen) return;
        if (eventRoot is { } root && OpenChoices.TryGetValue(root, out var current) && ReferenceEquals(current, this))
            OpenChoices.Remove(root);
        eventRoot = null;
        xamlRoot = null;
        viewport = null;
        RestoreSiblingZIndex();
    }

    private void RestoreSiblingZIndex()
    {
        foreach (var (element, value) in raisedElements)
        {
            if (value == DependencyProperty.UnsetValue) element.ClearValue(Canvas.ZIndexProperty);
            else element.SetValue(Canvas.ZIndexProperty, value);
        }
        raisedElements.Clear();
    }

    private void SetChevronRotation(float degrees, bool animate)
    {
        if (animate) Motion.AnimateRotation(Chevron, degrees, degrees > 0 ? Motion.Feedback : Motion.Exit);
        else Motion.SetRotation(Chevron, degrees);
    }

    private bool CanAnimate => Motion.AnimationsEnabled && Motion.IsActive(this) && !Motion.IsEntranceSuppressed(this);

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (IsOpen || menuTransition.IsRunning) Close(restoreFocus: false, animate: false);
    }

    private FrameworkElement? FindViewport()
    {
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ScrollView or ScrollViewer) return (FrameworkElement)parent;
        return null;
    }

    private void RaiseAboveSiblings()
    {
        for (DependencyObject element = this; VisualTreeHelper.GetParent(element) is { } parent && parent != viewport && parent != eventRoot; element = parent)
        {
            if (parent is not Panel panel || panel.Children.Count < 2 || element is not UIElement child) continue;
            var siblings = panel.Children.Where(item => !ReferenceEquals(item, child));
            var highest = siblings.Max(Canvas.GetZIndex);
            if (Canvas.GetZIndex(child) > highest) continue;
            raisedElements.Add((child, child.ReadLocalValue(Canvas.ZIndexProperty)));
            Canvas.SetZIndex(child, highest + 1);
        }
    }

    private void OnOutsidePress(object sender, PointerRoutedEventArgs args)
    {
        if (args.OriginalSource is DependencyObject source && !PageInputScope.Contains(this, source)) Close(restoreFocus: false);
    }

    private void OnPreviewKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled) return;
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = Close(restoreFocus: true);
            return;
        }
        if (!IsOpen || args.Key is not (VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End) ||
            xamlRoot is null || FocusManager.GetFocusedElement(xamlRoot) is not Button focused || !PageInputScope.Contains(MenuHost, focused)) return;

        var index = optionButtons.FindIndex(option => ReferenceEquals(option.Button, focused));
        if (index < 0) return;
        var target = args.Key switch
        {
            VirtualKey.Up => Math.Max(0, index - 1),
            VirtualKey.Down => Math.Min(optionButtons.Count - 1, index + 1),
            VirtualKey.Home => 0,
            _ => optionButtons.Count - 1,
        };
        args.Handled = optionButtons[target].Button.Focus(FocusState.Keyboard);
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Close(restoreFocus: false, animate: false);
    private void OnViewportChanged(object? sender, object args) => Close(restoreFocus: false, animate: false);

    void IMotionParticipant.SettleMotion()
    {
        if (!Motion.IsActive(this) || Motion.IsEntranceSuppressed(this)) Close(restoreFocus: false, animate: false);
        else menuTransition.Settle();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Close(restoreFocus: false, animate: false);
        menuTransition.Collapsed -= OnMenuCollapsed;
        menuTransition.Dispose();
        menuInput.Dispose();
        configuredOptions = [];
        Options.Children.Clear();
        optionButtons.Clear();
    }
}
