using System.Numerics;
using Mambo.App.Images;
using Mambo.App.Shell;
using Mambo.App.Themes;
using Mambo.App.ViewModels;
using Mambo.Core.Contracts;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Mambo.App.Views.Controls;

/// <summary>Two fixed text panels commit with the shared backdrop; only a committed slide is clickable.</summary>
public sealed partial class HeroCarousel : UserControl, IDisposable, IMotionParticipant
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(7);
    private readonly DispatcherQueueTimer timer;
    private readonly List<HeroSlideViewModel> slides = [];
    private WindowContext? window;
    private BrowseTransitionCoordinator? transitions;
    private WindowContrastObserver? contrastObserver;
    private WindowMotionObserver? motionObserver;
    private XamlRoot? observedRoot;
    private NavEntry? owner;
    private HeroSlideViewModel? displayedSlide;
    private HeroSlideViewModel? requestedSlide;
    private HeroSlideViewModel? restoredSlide;
    private HeroInfoPanel? displayedPanel;
    private CancellationTokenSource? loading;
    private CompositionScopedBatch? foregroundBatch;
    private TaskCompletionSource<bool>? foregroundCompletion;
    private int generation;
    private int requestedIndex = -1;
    private int requestedWidth;
    private long timerStartedAt;
    private bool requestPending;
    private bool hovering;
    private bool focused;
    private bool dotsHovering;
    private bool dotsFocused;
    private bool pageActive;
    private bool visibleEnough = true;
    private bool highContrast;
    private bool disposed;

    public HeroCarousel()
    {
        InitializeComponent();
        ElementCompositionPreview.SetIsTranslationEnabled(FirstInfo, true);
        ElementCompositionPreview.SetIsTranslationEnabled(SecondInfo, true);
        FirstInfo.Opacity = SecondInfo.Opacity = 0;
        SetPanelAccessible(FirstInfo, false);
        SetPanelAccessible(SecondInfo, false);
        Dots = new HeroDots();
        Dots.DotClicked += OnDotClicked;
        Dots.StepRequested += OnStepRequested;
        Dots.HoverChanged += OnDotsHoverChanged;
        Dots.FocusChanged += OnDotsFocusChanged;
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = Interval;
        timer.IsRepeating = false;
        timer.Tick += OnTimer;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    public HeroDots Dots { get; }
    public int Count => Math.Max(slides.Count, restoredSlide is null ? 0 : 1);
    internal HeroSlideViewModel? DisplayedSlide => displayedSlide;
    internal HeroSlideViewModel? RequestedSlide => requestedSlide;
    internal int PresentedInfoCount => (FirstInfo.Visibility == Visibility.Visible && FirstInfo.Slide is not null ? 1 : 0)
        + (SecondInfo.Visibility == Visibility.Visible && SecondInfo.Slide is not null ? 1 : 0);
    internal bool IsTimerRunning => timer.IsRunning;
    internal bool IsRequestPending => requestPending;
    internal Task PendingTransition { get; private set; } = Task.CompletedTask;
    internal Task PendingForeground => foregroundCompletion?.Task ?? Task.CompletedTask;

    public void Initialize(WindowContext windowContext, BrowseTransitionCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(windowContext);
        ArgumentNullException.ThrowIfNull(coordinator);
        if (window is not null) window.ActiveChanged -= OnWindowActiveChanged;
        if (transitions is not null) transitions.NavigationCompleted -= OnNavigationCompleted;
        contrastObserver?.Dispose();
        motionObserver?.Dispose();
        window = windowContext;
        transitions = coordinator;
        transitions.NavigationCompleted += OnNavigationCompleted;
        window.ActiveChanged += OnWindowActiveChanged;
        contrastObserver = new WindowContrastObserver(window, DispatcherQueue, ApplyContrast);
        motionObserver = new WindowMotionObserver(window, DispatcherQueue, ApplyMotion);
        ApplyContrast(contrastObserver.HighContrast);
        ApplyMotion(motionObserver.AnimationsEnabled);
    }

    internal void SetOwner(NavEntry entry)
    {
        CancelRequest();
        owner = entry;
        restoredSlide = transitions?.RestoredHero(entry);
        if (restoredSlide is not null) requestedSlide = restoredSlide;
    }

    public void SetSlides(IReadOnlyList<HeroSlideViewModel> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var count = Math.Min(8, items.Count);
        var unchanged = count == slides.Count;
        for (var i = 0; unchanged && i < count; i++) unchanged = items[i].HasSameContent(slides[i]);
        if (unchanged) return;
        slides.Clear();
        for (var i = 0; i < count; i++) slides.Add(items[i]);
        Dots.Build(count);
        Dots.SetActive(IndexOf(displayedSlide), animate: false);
        if (count == 0 && restoredSlide is null)
        {
            CancelRequest();
            displayedSlide = requestedSlide = null;
            displayedPanel = null;
            SettleForeground();
            FirstInfo.Clear();
            SecondInfo.Clear();
            Root.IsHitTestVisible = false;
            AutomationProperties.SetName(Root, "首页推荐");
            if (pageActive && owner is not null) RequestEmptyBackdrop(owner);
            return;
        }
        var next = restoredSlide ?? FindById(requestedSlide?.Id ?? displayedSlide?.Id) ?? slides.FirstOrDefault();
        if (next is not null) Request(next, animate: false);
        UpdateTimer();
    }

    public void SetPageActive(bool active)
    {
        pageActive = active;
        Root.IsHitTestVisible = active && displayedSlide is not null;
        Dots.SetInteractionActive(active);
        if (!active)
        {
            CancelRequest();
            requestedSlide = displayedSlide;
            SettleForeground();
            transitions?.SettleBackdrop();
            Dots.Settle();
            focused = dotsFocused = false;
        }
        else Resume();
        UpdateTimer();
    }

    public void SetVisibleFraction(double fraction)
    {
        visibleEnough = fraction >= 0.15;
        UpdateTimer();
    }

    private HeroSlideViewModel? FindById(string? id)
    {
        foreach (var slide in slides) if (slide.Id == id) return slide;
        return null;
    }
    private int IndexOf(HeroSlideViewModel? slide)
    {
        if (slide is not null)
            for (var i = 0; i < slides.Count; i++) if (slides[i].Id == slide.Id) return i;
        return -1;
    }
    private int PixelWidth => (int)Math.Ceiling(Math.Max(ActualWidth, 960) * (XamlRoot?.RasterizationScale ?? 1));
    private bool CanPresent => !disposed && pageActive && IsLoaded && owner is not null && transitions is not null && (window?.IsActive ?? true);
    private bool CanAnimate => CanPresent && !highContrast && (motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled)
        && Motion.IsActive(this) && !Motion.IsEntranceSuppressed(this);

    private void Resume()
    {
        if (!CanPresent) return;
        var slide = restoredSlide ?? FindById(requestedSlide?.Id ?? displayedSlide?.Id) ?? displayedSlide ?? slides.FirstOrDefault();
        if (slide is not null) Request(slide, animate: false, force: true);
    }

    private void Select(int index)
    {
        if (!pageActive || index < 0 || index >= slides.Count) return;
        restoredSlide = null;
        Request(slides[index], animate: true);
    }

    private void Request(HeroSlideViewModel slide, bool animate, bool force = false)
    {
        if (disposed) return;
        if (!force && requestedSlide is { } requested && slide.HasSameContent(requested)
            && (requestPending || displayedSlide is { } displayed && slide.HasSameContent(displayed))) return;
        requestedSlide = slide;
        requestedIndex = IndexOf(slide);
        if (!CanPresent) return;
        CancelRequest();
        requestedWidth = PixelWidth;
        var cancellation = new CancellationTokenSource();
        loading = cancellation;
        var request = new SlideRequest(slide, owner!, generation, animate && CanAnimate, requestedWidth, cancellation.Token);
        requestPending = true;
        if (displayedSlide is null)
        {
            FirstInfo.Show(slide, null, highContrast);
            FirstInfo.Visibility = Visibility.Visible;
            FirstInfo.Opacity = 1;
            ElementCompositionPreview.GetElementVisual(FirstInfo).Opacity = 1;
            SecondInfo.Visibility = Visibility.Collapsed;
        }
        timer.Stop();
        var logo = LoadLogoAsync(request);
        var presentation = PresentAsync(request);
        PendingTransition = presentation;
        ObserveRequest(Task.WhenAll(logo, presentation), request, cancellation);
    }

    private bool IsCurrent(SlideRequest request) => !disposed && pageActive && request.Generation == generation
        && ReferenceEquals(request.Owner, owner) && !request.Token.IsCancellationRequested;

    private async Task LoadLogoAsync(SlideRequest request)
    {
        if (highContrast || request.Slide.Logo is not { } logo || ImageLoader.Current is not { } loader) return;
        request.Logo = await loader.LoadAsync(logo, 360, XamlRoot?.RasterizationScale ?? 1, ImagePriority.Hero, request.Token);
        if (IsCurrent(request) && !highContrast && displayedSlide?.HasSameContent(request.Slide) == true)
            displayedPanel?.SetLogo(request.Logo);
    }

    private async Task PresentAsync(SlideRequest request)
    {
        PreparedBackdrop? prepared = null;
        try
        {
            prepared = await transitions!.PrepareBackdropAsync(request.Owner, request.Slide.Backdrop, request.DecodeWidth, request.Token);
            if (prepared is null) return;
            if (!IsCurrent(request)) return;
            // The background also gates third-image commits. This gate handles distinct titles sharing one image.
            if (foregroundBatch is not null && FindPanel(request.Slide) is null)
            {
                await PendingForeground.WaitAsync(request.Token);
                if (!IsCurrent(request)) return;
            }
            var adopted = prepared;
            prepared = null;
            var committed = await transitions.CommitBackdropAsync(request.Owner, adopted, request.Animate && CanAnimate, () =>
            {
                if (!IsCurrent(request)) return;
                CommitInfo(request);
            });
            if (!committed || !IsCurrent(request)) return;
            await PendingForeground.WaitAsync(request.Token);
        }
        finally
        {
            prepared?.Dispose();
            if (IsCurrent(request))
            {
                requestPending = false;
                UpdateTimer();
            }
        }
    }

    private async void ObserveRequest(Task task, SlideRequest request, CancellationTokenSource cancellation)
    {
        try { await task; }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (IsCurrent(request)) transitions?.ReportFailure(error);
        }
        finally
        {
            if (ReferenceEquals(loading, cancellation)) loading = null;
            cancellation.Dispose();
        }
    }

    private async void RequestEmptyBackdrop(NavEntry entry)
    {
        var requestGeneration = generation;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingTransition = completion.Task;
        try
        {
            var prepared = await transitions!.PrepareBackdropAsync(entry, null, PixelWidth, CancellationToken.None);
            if (prepared is null) return;
            if (disposed || !pageActive || requestGeneration != generation) { prepared.Dispose(); return; }
            await transitions.CommitBackdropAsync(entry, prepared, animate: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!disposed && pageActive && requestGeneration == generation) transitions?.ReportFailure(error);
        }
        finally { completion.TrySetResult(true); }
    }

    private HeroInfoPanel? FindPanel(HeroSlideViewModel slide)
    {
        if (FirstInfo.Slide?.HasSameContent(slide) == true) return FirstInfo;
        if (SecondInfo.Slide?.HasSameContent(slide) == true) return SecondInfo;
        return null;
    }

    private void CommitInfo(SlideRequest request)
    {
        var panel = FindPanel(request.Slide);
        var previous = displayedPanel;
        var previousIndex = IndexOf(displayedSlide);
        var nextIndex = IndexOf(request.Slide);
        var same = displayedSlide?.HasSameContent(request.Slide) == true;
        panel ??= ReferenceEquals(displayedPanel, FirstInfo) ? SecondInfo : FirstInfo;
        if (panel.Slide?.HasSameContent(request.Slide) != true) panel.Show(request.Slide, request.Logo, highContrast);
        else if (request.Logo is not null) panel.SetLogo(request.Logo);
        displayedSlide = request.Slide;
        displayedPanel = panel;
        transitions!.CommitHero(request.Owner, request.Slide);
        AutomationProperties.SetName(Root, request.Slide.Title);
        Root.IsHitTestVisible = pageActive;
        Dots.SetActive(nextIndex, request.Animate && CanAnimate);
        SetPanelAccessible(FirstInfo, ReferenceEquals(panel, FirstInfo));
        SetPanelAccessible(SecondInfo, ReferenceEquals(panel, SecondInfo));
        if (same) return;
        if (!request.Animate || !CanAnimate || previous is null)
        {
            SettleForeground();
            return;
        }
        var direction = previousIndex < 0 || nextIndex < 0 ? 1
            : previousIndex == slides.Count - 1 && nextIndex == 0 ? 1
            : previousIndex == 0 && nextIndex == slides.Count - 1 ? -1
            : nextIndex >= previousIndex ? 1 : -1;
        var wasVisible = panel.Visibility == Visibility.Visible;
        ReleaseForegroundBatch();
        panel.Visibility = Visibility.Visible;
        previous.Visibility = Visibility.Visible;
        var incoming = ElementCompositionPreview.GetElementVisual(panel);
        var outgoing = ElementCompositionPreview.GetElementVisual(previous);
        if (!wasVisible)
        {
            incoming.Opacity = 0;
            incoming.Properties.InsertVector3("Translation", new Vector3(direction * 14f, 0, 0));
        }
        Motion.SetEntranceSuppressed(InfoHost, true);
        var compositor = incoming.Compositor;
        foregroundBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        foregroundBatch.Completed += OnForegroundCompleted;
        foregroundCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var enterEase = Motion.CreateEasing(compositor, Motion.EaseOut);
        using var exitEase = Motion.CreateEasing(compositor, Motion.EaseIn);
        using var fadeIn = compositor.CreateScalarKeyFrameAnimation();
        fadeIn.Duration = Motion.Content;
        fadeIn.InsertKeyFrame(1, 1, enterEase);
        using var slideIn = compositor.CreateVector3KeyFrameAnimation();
        slideIn.Duration = Motion.Content;
        slideIn.InsertKeyFrame(1, Vector3.Zero, enterEase);
        using var fadeOut = compositor.CreateScalarKeyFrameAnimation();
        fadeOut.Duration = Motion.Exit;
        fadeOut.InsertKeyFrame(1, 0, exitEase);
        using var slideOut = compositor.CreateVector3KeyFrameAnimation();
        slideOut.Duration = Motion.Exit;
        slideOut.InsertKeyFrame(1, new Vector3(-direction * 10f, 0, 0), exitEase);
        incoming.StartAnimation("Opacity", fadeIn);
        incoming.Properties.StartAnimation("Translation", slideIn);
        outgoing.StartAnimation("Opacity", fadeOut);
        outgoing.Properties.StartAnimation("Translation", slideOut);
        foregroundBatch.End();
    }

    private static void SetPanelAccessible(HeroInfoPanel panel, bool active) => panel.SetPresented(active);

    private void OnForegroundCompleted(object sender, CompositionBatchCompletedEventArgs args)
    {
        if (ReferenceEquals(sender, foregroundBatch)) SettleForeground();
    }

    private void ReleaseForegroundBatch()
    {
        if (foregroundBatch is not null)
        {
            foregroundBatch.Completed -= OnForegroundCompleted;
            foregroundBatch.Dispose();
            foregroundBatch = null;
        }
        var completion = foregroundCompletion;
        foregroundCompletion = null;
        completion?.TrySetResult(true);
    }

    private void SettleForeground()
    {
        ReleaseForegroundBatch();
        SettlePanel(FirstInfo);
        SettlePanel(SecondInfo);
        Motion.SetEntranceSuppressed(InfoHost, false);
    }

    private void SettlePanel(HeroInfoPanel panel)
    {
        var visual = ElementCompositionPreview.GetElementVisual(panel);
        visual.StopAnimation("Opacity");
        visual.Properties.StopAnimation("Translation");
        var active = ReferenceEquals(panel, displayedPanel);
        panel.Opacity = 1;
        visual.Opacity = active ? 1 : 0;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        panel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        SetPanelAccessible(panel, active);
    }

    void IMotionParticipant.SettleMotion() { SettleForeground(); Dots.Settle(); UpdateTimer(); }

    private void CancelRequest()
    {
        generation++;
        loading?.Cancel();
        loading = null;
        requestPending = false;
        PendingTransition = Task.CompletedTask;
        timer.Stop();
    }

    private void ApplyContrast(bool value)
    {
        if (disposed) return;
        var changed = value != highContrast;
        highContrast = value;
        FirstInfo.SetContrast(value);
        SecondInfo.SetContrast(value);
        Dots.SetMotionEnabled(!value && (motionObserver?.AnimationsEnabled ?? Motion.AnimationsEnabled));
        if (value)
        {
            CancelRequest();
            SettleForeground();
            Dots.Settle();
        }
        if (changed) Resume();
        UpdateTimer();
    }

    private void ApplyMotion(bool enabled)
    {
        Dots.SetMotionEnabled(enabled && !highContrast);
        if (!enabled) SettleForeground();
        UpdateTimer();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (observedRoot is not null) observedRoot.Changed -= OnXamlRootChanged;
        observedRoot = XamlRoot;
        if (observedRoot is not null) observedRoot.Changed += OnXamlRootChanged;
        Resume();
        UpdateTimer();
    }
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (observedRoot is not null) observedRoot.Changed -= OnXamlRootChanged;
        observedRoot = null;
        CancelRequest();
        SettleForeground();
        Dots.Settle();
    }
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpgradeResolution();
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpgradeResolution();
    private void UpgradeResolution()
    {
        if (CanPresent && !highContrast && requestedSlide is { } slide && PixelWidth > requestedWidth)
            Request(slide, animate: false, force: true);
    }
    private void OnNavigationCompleted(NavEntry entry)
    {
        if (ReferenceEquals(entry, owner)) UpdateTimer();
    }
    private void OnWindowActiveChanged(object? sender, EventArgs e)
    {
        if (window?.IsActive == false)
        {
            CancelRequest();
            SettleForeground();
            Dots.Settle();
        }
        else Resume();
        UpdateTimer();
    }

    private bool ShouldRunTimer => CanAnimate && (slides.Count > 1 || slides.Count > 0 && restoredSlide is not null && IndexOf(displayedSlide) < 0)
        && !requestPending && foregroundBatch is null && !(transitions?.Backdrop?.IsTransitioning ?? false)
        && !hovering && !focused && !dotsHovering && !dotsFocused && visibleEnough;

    private void UpdateTimer()
    {
        if (ShouldRunTimer)
        {
            if (timer.IsRunning) return;
            timerStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            timer.Interval = Interval;
            timer.Start();
        }
        else
            timer.Stop();
    }
    private void OnTimer(DispatcherQueueTimer sender, object args)
    {
        timer.Stop();
        if (!ShouldRunTimer) return;
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(timerStartedAt);
        if (elapsed < Interval)
        {
            timer.Interval = Interval - elapsed;
            timer.Start();
            return;
        }
        var current = IndexOf(displayedSlide);
        Select((current + 1) % slides.Count);
    }
    private void OnDotClicked(object? sender, int index) => Select(index);
    private void OnStepRequested(object? sender, int step)
    {
        if (slides.Count > 1) Select(((requestPending ? requestedIndex : IndexOf(displayedSlide)) + step + slides.Count) % slides.Count);
    }
    private void OnDotsHoverChanged(object? sender, bool hover) { dotsHovering = hover; UpdateTimer(); }
    private void OnDotsFocusChanged(object? sender, bool focus) { dotsFocused = focus; UpdateTimer(); }
    private void OnPointerEntered(object sender, PointerRoutedEventArgs e) { hovering = true; UpdateTimer(); }
    private void OnPointerExited(object sender, PointerRoutedEventArgs e) { hovering = false; UpdateTimer(); }
    private void OnFocusChanged(object sender, RoutedEventArgs e) { focused = Root.FocusState != FocusState.Unfocused; UpdateTimer(); }
    private void OnClick(object sender, RoutedEventArgs e)
    {
        if (!disposed && pageActive && displayedSlide is { } slide) transitions?.OpenHero(slide);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CancelRequest();
        SettleForeground();
        timer.Tick -= OnTimer;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        SizeChanged -= OnSizeChanged;
        if (window is not null) window.ActiveChanged -= OnWindowActiveChanged;
        if (observedRoot is not null) observedRoot.Changed -= OnXamlRootChanged;
        observedRoot = null;
        if (transitions is not null) transitions.NavigationCompleted -= OnNavigationCompleted;
        contrastObserver?.Dispose();
        motionObserver?.Dispose();
        Dots.DotClicked -= OnDotClicked;
        Dots.StepRequested -= OnStepRequested;
        Dots.HoverChanged -= OnDotsHoverChanged;
        Dots.FocusChanged -= OnDotsFocusChanged;
        Dots.Dispose();
        FirstInfo.Clear();
        SecondInfo.Clear();
        displayedSlide = requestedSlide = restoredSlide = null;
        owner = null;
        transitions = null;
        window = null;
    }

    private sealed class SlideRequest(HeroSlideViewModel slide, NavEntry owner, int generation, bool animate, int decodeWidth, CancellationToken token)
    {
        internal HeroSlideViewModel Slide { get; } = slide;
        internal NavEntry Owner { get; } = owner;
        internal int Generation { get; } = generation;
        internal CancellationToken Token { get; } = token;
        internal bool Animate { get; } = animate;
        internal int DecodeWidth { get; } = decodeWidth;
        internal ImageSource? Logo { get; set; }
    }
}

/// <summary>标题栏里的无框流体轮播圆点：等距让位 + GPU 弹簧滑移；左右箭头平时隐去，悬停或聚焦时轻盈浮现。</summary>
public sealed partial class HeroDots : Grid, IDisposable
{
    private const double DotSize = 6;
    private const double ActiveWidth = 20;
    private const double Gap = 8;
    private const double Step = DotSize + Gap;
    private const double Extra = ActiveWidth - DotSize;
    private const double TrackPad = Gap / 2;
    private readonly List<DotItem> dots = [];
    private readonly StackPanel row;
    private readonly Grid track;
    private readonly Grid visualLayer;
    private readonly Grid hitLayer;
    private readonly Border activePill;
    private readonly Visual activeVisual;
    private readonly Button previous;
    private readonly Button next;
    private readonly Visual previousVisual;
    private readonly Visual nextVisual;
    private int activeIndex = -1;
    private int hoveredIndex = -1;
    private int focusGeneration;
    private bool pointerInside;
    private bool focusInside;
    private bool arrowsShown;
    private bool motionEnabled = true;
    private bool interactionActive = true;
    private bool disposed;

    public HeroDots()
    {
        var resources = Application.Current.Resources;
        Height = 28;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        VerticalAlignment = VerticalAlignment.Center;
        previous = Arrow("IconChevronLeft", "上一张推荐", -1);
        next = Arrow("IconChevronRight", "下一张推荐", 1);

        ElementCompositionPreview.SetIsTranslationEnabled(previous, true);
        ElementCompositionPreview.SetIsTranslationEnabled(next, true);
        previousVisual = ElementCompositionPreview.GetElementVisual(previous);
        nextVisual = ElementCompositionPreview.GetElementVisual(next);
        SetArrowsVisual(visible: false, animate: false);

        activePill = new Border
        {
            Style = XamlResources.Style(resources, "HeroDotActiveStyle"),
            IsHitTestVisible = false,
        };
        ElementCompositionPreview.SetIsTranslationEnabled(activePill, true);
        activeVisual = ElementCompositionPreview.GetElementVisual(activePill);
        activeVisual.CenterPoint = new Vector3((float)(ActiveWidth / 2), (float)(DotSize / 2), 0);
        activeVisual.Opacity = 0;

        visualLayer = new Grid { IsHitTestVisible = false, Height = 24, VerticalAlignment = VerticalAlignment.Center };
        hitLayer = new Grid { Height = 24, VerticalAlignment = VerticalAlignment.Center };
        track = new Grid { Height = 24, VerticalAlignment = VerticalAlignment.Center };
        track.Children.Add(visualLayer);
        track.Children.Add(hitLayer);

        row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(previous);
        row.Children.Add(track);
        row.Children.Add(next);
        Children.Add(row);

        PointerEntered += OnPointerEntered;
        PointerExited += OnPointerExited;
        GotFocus += OnFocusChanged;
        LostFocus += OnFocusChanged;
        Unloaded += OnUnloaded;
    }

    public event EventHandler<int>? DotClicked;
    public event EventHandler<int>? StepRequested;
    public event EventHandler<bool>? HoverChanged;
    public event EventHandler<bool>? FocusChanged;

    internal int ActiveIndex => activeIndex;
    internal Button DotButton(int index) => dots[index].Button;
    internal bool HasFocusedButton => previous.FocusState != FocusState.Unfocused || next.FocusState != FocusState.Unfocused
        || dots.Any(dot => dot.Button.FocusState != FocusState.Unfocused);

    private Button Arrow(string icon, string name, int step)
    {
        var resources = Application.Current.Resources;
        var button = new Button
        {
            Style = XamlResources.Style(resources, "IconButtonStyle"),
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
            Content = new LineIcon { Glyph = (string)resources[icon], Width = 12, Height = 12, StrokeWidth = 2.2 },
        };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => { if (interactionActive) StepRequested?.Invoke(this, step); };
        return button;
    }

    public void Build(int count)
    {
        Settle();
        var resources = Application.Current.Resources;
        visualLayer.Children.Clear();
        hitLayer.Children.Clear();
        dots.Clear();
        hoveredIndex = -1;

        var totalVisualWidth = count > 0 ? (count - 1) * Step + ActiveWidth : 0;
        track.Width = count > 0 ? totalVisualWidth + TrackPad * 2 : 0;

        for (var i = 0; i < count; i++)
        {
            var number = i;
            var host = new Grid
            {
                Width = DotSize, Height = DotSize,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            var baseDot = new Border { Style = XamlResources.Style(resources, "HeroDotStyle") };
            var hoverDot = new Border { Style = XamlResources.Style(resources, "HeroDotHoverStyle") };
            Motion.SetOpacity(hoverDot, 0f);
            host.Children.Add(baseDot);
            host.Children.Add(hoverDot);

            ElementCompositionPreview.SetIsTranslationEnabled(host, true);
            var visual = ElementCompositionPreview.GetElementVisual(host);
            visual.CenterPoint = new Vector3((float)(DotSize / 2), (float)(DotSize / 2), 0);

            var button = new Button
            {
                Style = XamlResources.Style(resources, "HeroDotButtonStyle"),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsTabStop = interactionActive,
            };
            AutomationProperties.SetName(button, $"切换到第 {i + 1} 个推荐");
            button.Click += (_, _) => { if (interactionActive) DotClicked?.Invoke(this, number); };
            button.PointerEntered += (_, _) => OnDotHover(number, true);
            button.PointerExited += (_, _) => OnDotHover(number, false);

            visualLayer.Children.Add(host);
            hitLayer.Children.Add(button);
            dots.Add(new DotItem(host, hoverDot, visual, button));
        }

        visualLayer.Children.Add(activePill);
        Visibility = count >= 2 ? Visibility.Visible : Visibility.Collapsed;
        SetActive(activeIndex, animate: false);
    }

    private void OnDotHover(int index, bool entered)
    {
        if (index < 0 || index >= dots.Count) return;
        hoveredIndex = entered ? index : hoveredIndex == index ? -1 : hoveredIndex;
        if (index == activeIndex) return;
        var item = dots[index];
        var animate = motionEnabled && Motion.AnimationsEnabled && IsLoaded;
        if (entered)
        {
            if (animate)
            {
                Motion.AnimateScale(item.Host, new Vector3(1.35f, 1.35f, 1f), Motion.Feedback);
                Motion.AnimateOpacity(item.HoverFill, 1f, Motion.Feedback);
            }
            else
            {
                Motion.SetScale(item.Host, new Vector3(1.35f, 1.35f, 1f));
                Motion.SetOpacity(item.HoverFill, 1f);
            }
        }
        else
        {
            if (animate)
            {
                Motion.AnimateScale(item.Host, Vector3.One, Motion.Exit);
                Motion.AnimateOpacity(item.HoverFill, 0f, Motion.Exit);
            }
            else
            {
                Motion.SetScale(item.Host, Vector3.One);
                Motion.SetOpacity(item.HoverFill, 0f);
            }
        }
    }

    private static double PillX(int active) => TrackPad + active * Step;
    private static double DotX(int index, int active) => TrackPad + (index < active ? index * Step : index == active ? active * Step + Extra / 2 : index * Step + Extra);

    private void UpdateHitLayout(int active)
    {
        for (var i = 0; i < dots.Count; i++)
        {
            var isCurrent = i == active;
            var visualLeft = TrackPad + (i <= active ? i * Step : i * Step + Extra);
            var visualWidth = isCurrent ? ActiveWidth : DotSize;
            var button = dots[i].Button;
            button.Width = visualWidth + Gap;
            button.Margin = new Thickness(Math.Max(0, visualLeft - Gap / 2), 0, 0, 0);
        }
    }

    public void SetActive(int index, bool animate = true)
    {
        var previousIndex = activeIndex;
        activeIndex = index;
        var valid = index >= 0 && index < dots.Count;
        var canGlide = valid && animate && motionEnabled && Motion.AnimationsEnabled && IsLoaded;

        if (!valid)
        {
            activeVisual.StopAnimation("Opacity");
            activeVisual.Opacity = 0;
            for (var i = 0; i < dots.Count; i++)
            {
                SetDotInstant(dots[i], (float)(TrackPad + i * Step), 1f, Vector3.One);
                Motion.SetOpacity(dots[i].HoverFill, 0f);
            }
            return;
        }

        UpdateHitLayout(index);
        var pillTarget = new Vector3((float)PillX(index), 0, 0);
        if (!canGlide || previousIndex < 0 || previousIndex >= dots.Count)
        {
            activeVisual.StopAnimation("Translation");
            activeVisual.Properties.StopAnimation("Translation");
            activeVisual.StopAnimation("Scale");
            activeVisual.StopAnimation("Opacity");
            activeVisual.Properties.InsertVector3("Translation", pillTarget);
            activeVisual.Scale = Vector3.One;
            activeVisual.Opacity = 1f;
            for (var i = 0; i < dots.Count; i++)
            {
                var isCurrent = i == index;
                var hovered = !isCurrent && i == hoveredIndex;
                SetDotInstant(dots[i], (float)DotX(i, index), isCurrent ? 0f : 1f, hovered ? new Vector3(1.35f, 1.35f, 1f) : Vector3.One);
                Motion.SetOpacity(dots[i].HoverFill, hovered ? 1f : 0f);
            }
            return;
        }

        if (index == previousIndex && activeVisual.Opacity >= 0.99f) return;

        var compositor = activeVisual.Compositor;
        activeVisual.Opacity = 1f;

        // 液滴式“前伸后收”动效：前端先探向目标位把长条拉长，尾端随后轻快收拢并微幅缓冲落位。
        var oldX = PillX(previousIndex);
        var newX = PillX(index);
        var delta = newX - oldX;
        var direction = Math.Sign(delta);
        var stepDist = Math.Abs(delta);
        var extraStretch = Math.Min(stepDist * 0.95, 19.0);
        var stretchedWidth = ActiveWidth + extraStretch;
        var stretchX = (float)(stretchedWidth / ActiveWidth);
        var stretchY = (float)Math.Clamp(1.0 - extraStretch * 0.0095, 0.80, 0.90);
        var leadProgress = stepDist > Step ? 0.86 : 0.92;
        double midLeft, midRight;
        if (direction >= 0)
        {
            midRight = oldX + ActiveWidth + stepDist * leadProgress;
            midLeft = midRight - stretchedWidth;
        }
        else
        {
            midLeft = oldX - stepDist * leadProgress;
            midRight = midLeft + stretchedWidth;
        }
        var midX = (float)((midLeft + midRight - ActiveWidth) / 2.0);
        var overshoot = (float)(direction * (stepDist > Step ? 1.8 : 1.3));
        var landScaleX = stepDist > Step ? 0.88f : 0.90f;
        var landScaleY = stepDist > Step ? 1.07f : 1.05f;
        var duration = TimeSpan.FromMilliseconds(stepDist > Step ? 420 : 370);

        using var launchEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
        using var pullEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.25f, 0.92f), new Vector2(0.32f, 1f));
        using var settleEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.30f, 0f), new Vector2(0.20f, 1f));

        using var pillMove = compositor.CreateVector3KeyFrameAnimation();
        pillMove.Duration = duration;
        pillMove.InsertKeyFrame(0.36f, new Vector3(midX, 0, 0), launchEase);
        pillMove.InsertKeyFrame(0.72f, new Vector3((float)newX + overshoot, 0, 0), pullEase);
        pillMove.InsertKeyFrame(1f, pillTarget, settleEase);
        activeVisual.Properties.StartAnimation("Translation", pillMove);

        using var pillScale = compositor.CreateVector3KeyFrameAnimation();
        pillScale.Duration = duration;
        pillScale.InsertKeyFrame(0.36f, new Vector3(stretchX, stretchY, 1f), launchEase);
        pillScale.InsertKeyFrame(0.72f, new Vector3(landScaleX, landScaleY, 1f), pullEase);
        pillScale.InsertKeyFrame(1f, Vector3.One, settleEase);
        activeVisual.StartAnimation("Scale", pillScale);

        for (var i = 0; i < dots.Count; i++)
        {
            var item = dots[i];
            var isCurrent = i == index;
            var wasCurrent = i == previousIndex;
            var dotTarget = new Vector3((float)DotX(i, index), 0, 0);

            using var dotMove = compositor.CreateVector3KeyFrameAnimation();
            dotMove.Duration = TimeSpan.FromMilliseconds(340);
            dotMove.InsertKeyFrame(1f, dotTarget, launchEase);
            item.Visual.Properties.StartAnimation("Translation", dotMove);

            if (isCurrent)
            {
                Motion.AnimateOpacity(item.Host, 0f, TimeSpan.FromMilliseconds(110));
                Motion.AnimateScale(item.Host, new Vector3(0.45f, 0.45f, 1f), TimeSpan.FromMilliseconds(120));
                Motion.SetOpacity(item.HoverFill, 0f);
            }
            else if (wasCurrent)
            {
                using var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.DelayTime = TimeSpan.FromMilliseconds(85);
                fade.Duration = TimeSpan.FromMilliseconds(180);
                fade.InsertKeyFrame(1f, 1f, launchEase);
                item.Visual.StartAnimation("Opacity", fade);

                var hovered = i == hoveredIndex;
                var endScale = hovered ? new Vector3(1.35f, 1.35f, 1f) : Vector3.One;
                using var grow = compositor.CreateVector3KeyFrameAnimation();
                grow.DelayTime = TimeSpan.FromMilliseconds(75);
                grow.Duration = TimeSpan.FromMilliseconds(240);
                grow.InsertKeyFrame(0f, new Vector3(0.45f, 0.45f, 1f));
                grow.InsertKeyFrame(0.68f, new Vector3(1.12f, 1.12f, 1f), launchEase);
                grow.InsertKeyFrame(1f, endScale, settleEase);
                item.Visual.StartAnimation("Scale", grow);
                Motion.AnimateOpacity(item.HoverFill, hovered ? 1f : 0f, Motion.Feedback);
            }
            else
            {
                var hovered = i == hoveredIndex;
                Motion.SetOpacity(item.Host, 1f);
                Motion.SetScale(item.Host, hovered ? new Vector3(1.35f, 1.35f, 1f) : Vector3.One);
                Motion.SetOpacity(item.HoverFill, hovered ? 1f : 0f);
            }
        }
    }

    private static void SetDotInstant(DotItem item, float x, float opacity, Vector3 scale)
    {
        item.Visual.StopAnimation("Translation");
        item.Visual.Properties.StopAnimation("Translation");
        item.Visual.StopAnimation("Opacity");
        item.Visual.StopAnimation("Scale");
        item.Visual.Properties.InsertVector3("Translation", new Vector3(x, 0, 0));
        item.Visual.Opacity = opacity;
        item.Visual.Scale = scale;
    }

    private void UpdateArrowsVisibility()
    {
        var shouldShow = (pointerInside || focusInside) && interactionActive;
        if (shouldShow == arrowsShown) return;
        arrowsShown = shouldShow;
        SetArrowsVisual(shouldShow, animate: motionEnabled && Motion.AnimationsEnabled && IsLoaded);
    }

    private void SetArrowsVisual(bool visible, bool animate)
    {
        var targetOpacity = visible ? 1f : 0f;
        var prevOffset = visible ? Vector3.Zero : new Vector3(4f, 0, 0);
        var nextOffset = visible ? Vector3.Zero : new Vector3(-4f, 0, 0);
        if (!animate)
        {
            previousVisual.StopAnimation("Opacity");
            previousVisual.Properties.StopAnimation("Translation");
            previousVisual.Opacity = targetOpacity;
            previousVisual.Properties.InsertVector3("Translation", prevOffset);
            nextVisual.StopAnimation("Opacity");
            nextVisual.Properties.StopAnimation("Translation");
            nextVisual.Opacity = targetOpacity;
            nextVisual.Properties.InsertVector3("Translation", nextOffset);
            return;
        }
        var duration = visible ? TimeSpan.FromMilliseconds(180) : Motion.Exit;
        var compositor = previousVisual.Compositor;
        using var easing = Motion.CreateEasing(compositor, visible ? Motion.EaseOut : Motion.EaseIn);
        StartArrowAnimation(previousVisual, targetOpacity, prevOffset, duration, easing);
        StartArrowAnimation(nextVisual, targetOpacity, nextOffset, duration, easing);
    }

    private static void StartArrowAnimation(Visual visual, float opacity, Vector3 translation, TimeSpan duration, CompositionEasingFunction easing)
    {
        var compositor = visual.Compositor;
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = duration;
        fade.InsertKeyFrame(1f, opacity, easing);
        visual.StartAnimation("Opacity", fade);

        using var move = compositor.CreateVector3KeyFrameAnimation();
        move.Duration = duration;
        move.InsertKeyFrame(1f, translation, easing);
        visual.Properties.StartAnimation("Translation", move);
    }

    internal void SetMotionEnabled(bool enabled) { motionEnabled = enabled; if (!enabled) Settle(); }
    internal void SetInteractionActive(bool active)
    {
        interactionActive = active;
        IsHitTestVisible = active;
        previous.IsTabStop = next.IsTabStop = active;
        foreach (var item in dots) item.Button.IsTabStop = active;
        if (!active)
        {
            focusGeneration++;
            pointerInside = false;
            focusInside = false;
            hoveredIndex = -1;
            arrowsShown = false;
            SetArrowsVisual(visible: false, animate: false);
            Settle();
        }
    }
    internal void Settle()
    {
        var valid = activeIndex >= 0 && activeIndex < dots.Count;
        activeVisual.StopAnimation("Translation");
        activeVisual.Properties.StopAnimation("Translation");
        activeVisual.StopAnimation("Scale");
        activeVisual.StopAnimation("Opacity");
        activeVisual.Scale = Vector3.One;
        activeVisual.Opacity = valid ? 1f : 0f;
        if (valid)
        {
            UpdateHitLayout(activeIndex);
            activeVisual.Properties.InsertVector3("Translation", new Vector3((float)PillX(activeIndex), 0, 0));
        }
        for (var i = 0; i < dots.Count; i++)
        {
            var isCurrent = valid && i == activeIndex;
            var x = valid ? DotX(i, activeIndex) : TrackPad + i * Step;
            SetDotInstant(dots[i], (float)x, isCurrent ? 0f : 1f, Vector3.One);
            Motion.SetOpacity(dots[i].HoverFill, 0f);
        }
        SetArrowsVisual(arrowsShown, animate: false);
    }
    private void OnPointerEntered(object sender, PointerRoutedEventArgs e) { pointerInside = true; UpdateArrowsVisibility(); HoverChanged?.Invoke(this, true); }
    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        pointerInside = false;
        if (hoveredIndex >= 0 && hoveredIndex < dots.Count) OnDotHover(hoveredIndex, false);
        hoveredIndex = -1;
        UpdateArrowsVisibility();
        HoverChanged?.Invoke(this, false);
    }
    private void OnFocusChanged(object sender, RoutedEventArgs e)
    {
        var generation = ++focusGeneration;
        if (e.OriginalSource is Control { FocusState: not FocusState.Unfocused })
        {
            focusInside = true;
            UpdateArrowsVisibility();
            FocusChanged?.Invoke(this, true);
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (disposed || generation != focusGeneration) return;
            DependencyObject? current = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            while (current is not null && !ReferenceEquals(current, this)) current = VisualTreeHelper.GetParent(current);
            focusInside = current is not null;
            UpdateArrowsVisibility();
            FocusChanged?.Invoke(this, focusInside);
        });
    }
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        focusGeneration++;
        pointerInside = false;
        focusInside = false;
        hoveredIndex = -1;
        arrowsShown = false;
        Settle();
        FocusChanged?.Invoke(this, false);
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        focusGeneration++;
        Settle();
        PointerEntered -= OnPointerEntered;
        PointerExited -= OnPointerExited;
        GotFocus -= OnFocusChanged;
        LostFocus -= OnFocusChanged;
        Unloaded -= OnUnloaded;
        visualLayer.Children.Clear();
        hitLayer.Children.Clear();
        dots.Clear();
    }

    private sealed record DotItem(Grid Host, Border HoverFill, Visual Visual, Button Button);
}
