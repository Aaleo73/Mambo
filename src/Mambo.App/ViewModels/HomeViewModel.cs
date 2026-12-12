using System.Collections.Immutable;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Mambo.App.Shell;
using Mambo.Core.Contracts;

namespace Mambo.App.ViewModels;

/// <summary>
/// 首页内容：hero、"最近播放"行、每个可播放库一行"最新"。
/// 媒体库列表决定整体状态（加载中 → 骨架屏，失败 → "首页加载失败"）；各行独立失败、独立重试。
/// </summary>
public sealed partial class HomeViewModel : ObservableObject, IDisposable
{
    private readonly ILibraryService library;
    private readonly Navigator navigator;
    private readonly CancellationTokenSource scope = new();
    private readonly IQuery<ImmutableArray<MediaLibrary>> libraries = null!;
    private readonly IQuery<ImmutableArray<MediaItem>> hero = null!;
    private readonly Dictionary<string, RailViewModel> latest = [];
    private ImmutableArray<MediaLibrary> lastLibraries;
    private ImmutableArray<MediaItem> lastHero;

    public HomeViewModel(ILibraryService library, Navigator navigator)
    {
        this.library = library;
        this.navigator = navigator;
        try
        {
            libraries = library.ObserveLibraries(scope.Token);
            hero = library.ObserveHero(scope.Token);
            ContinueWatching = new RailViewModel("最近播放", () => library.ObserveContinueWatching(scope.Token), CardContext.ContinueWatching, landscape: true,
                "查看全部", () => navigator.Navigate(Route.Recent));
            libraries.Updated += OnLibrariesUpdated;
            hero.Updated += OnHeroUpdated;
            OnLibrariesUpdated(null, EventArgs.Empty);
            OnHeroUpdated(null, EventArgs.Empty);
        }
        catch
        {
            FailedConstruction.Release(scope.Cancel,
                () => { if (libraries is not null) libraries.Updated -= OnLibrariesUpdated; },
                () => { if (hero is not null) hero.Updated -= OnHeroUpdated; },
                () => libraries?.Dispose(), () => hero?.Dispose(), () => ContinueWatching?.Dispose(),
                () => { foreach (var rail in LatestRails) FailedConstruction.Release(rail.Dispose); }, scope.Dispose);
            throw;
        }
    }

    public RailViewModel ContinueWatching { get; }
    public ObservableCollection<RailViewModel> LatestRails { get; } = [];
    public IReadOnlyList<HeroSlideViewModel> Slides { get; private set; } = [];

    public event EventHandler? SlidesChanged;

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    internal partial bool IsHeroLoading { get; private set; }

    [ObservableProperty]
    public partial bool HasError { get; private set; }

    [ObservableProperty]
    public partial bool HasContent { get; private set; }

    public async Task RefreshAsync()
    {
        var work = new List<Task> { libraries.RefreshAsync(), hero.RefreshAsync(), ContinueWatching.RefreshAsync() };
        work.AddRange(LatestRails.Select(r => r.RefreshAsync()));
        try { await Task.WhenAll(work); }
        catch (OperationCanceledException) { }
    }

    public void Retry() => _ = RefreshAsync();

    public void Dispose()
    {
        libraries.Updated -= OnLibrariesUpdated;
        hero.Updated -= OnHeroUpdated;
        scope.Cancel();
        libraries.Dispose();
        hero.Dispose();
        ContinueWatching.Dispose();
        foreach (var rail in LatestRails) rail.Dispose();
        scope.Dispose();
    }

    private void OnLibrariesUpdated(object? sender, EventArgs e)
    {
        var items = libraries.ItemsOrEmpty();
        if (items != lastLibraries)
        {
            SyncLibraries(items);
            lastLibraries = items;
        }
        IsLoading = !libraries.IsInitialized && libraries.Error is null;
        HasError = libraries.Error is not null && !libraries.IsInitialized;
        HasContent = libraries.IsInitialized;
    }

    private void SyncLibraries(ImmutableArray<MediaLibrary> items)
    {
        var wanted = items.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in latest.Keys.Where(id => !wanted.Contains(id)).ToList())
        {
            LatestRails.Remove(latest[stale]);
            latest[stale].Dispose();
            latest.Remove(stale);
        }
        var position = 0;
        foreach (var item in items)
        {
            if (!latest.TryGetValue(item.Id, out var rail))
            {
                var id = item.Id;
                rail = new RailViewModel(item.Name, () => library.ObserveLatest(id, scope.Token), CardContext.Latest, landscape: false,
                    "查看全部", () => navigator.Navigate(Route.Library(id)));
                latest[id] = rail;
                LatestRails.Insert(Math.Min(position, LatestRails.Count), rail);
            }
            else if (position < LatestRails.Count && !ReferenceEquals(LatestRails[position], rail))
            {
                LatestRails.Move(LatestRails.IndexOf(rail), Math.Min(position, LatestRails.Count - 1));
            }
            position++;
        }
    }

    private void OnHeroUpdated(object? sender, EventArgs e)
    {
        IsHeroLoading = !hero.IsInitialized && hero.Error is null;
        var items = hero.ItemsOrEmpty();
        if (items == lastHero) return;
        lastHero = items;
        var slides = items.Where(i => i.Images.Length > 0).Select(i => new HeroSlideViewModel(i)).ToList();
        if (slides.Count == Slides.Count && slides.Where((slide, index) => !slide.HasSameContent(Slides[index])).Any() == false) return;
        Slides = slides;
        SlidesChanged?.Invoke(this, EventArgs.Empty);
    }
}
