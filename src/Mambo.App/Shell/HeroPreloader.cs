using System.Collections.Immutable;
using Mambo.App.Images;
using Mambo.App.ViewModels;
using Mambo.Core.Contracts;

namespace Mambo.App.Shell;

/// <summary>
/// 首页 Hero 分层错峰预热器（严格 1 并发、后台让路）：
/// 1. 首页首屏内容就绪后再延迟启动，绝不拖慢冷启动与首页加载；
/// 2. 当前展示的 Hero 稳定 400ms（或悬停时立即）完整预热：详情 + 季/续播/首屏剧集 + 首屏缩略图；
/// 3. 空闲后串行预热其余 Hero 的纯元数据（不拉图），轮播切到该项时再补预热首屏缩略图。
/// </summary>
internal sealed class HeroPreloader(ILibraryService library, Func<double> scaleProvider) : IDisposable
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan ActiveSlideDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan BackgroundStartDelay = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan BackgroundGap = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan FreshWindow = TimeSpan.FromSeconds(50);
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(8);
    private const int EpisodeThumbCount = 4;
    private const int PersonThumbCount = 6;

    private readonly ILibraryService library = library ?? throw new ArgumentNullException(nameof(library));
    private readonly Func<double> scaleProvider = scaleProvider ?? throw new ArgumentNullException(nameof(scaleProvider));
    private readonly Dictionary<string, long> warmedMetadata = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> warmedImages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<(ImageRef Image, double DipWidth)>> cachedThumbs = new(StringComparer.Ordinal);
    private IReadOnlyList<HeroSlideViewModel> slides = [];
    private HeroSlideViewModel? displayedSlide;
    private CancellationTokenSource? runCts;
    private bool active;
    private bool initialGatePassed;
    private bool disposed;

    internal void SetSlides(IReadOnlyList<HeroSlideViewModel> items)
    {
        if (disposed) return;
        slides = items;
        Restart(immediateActive: false);
    }

    internal void SetDisplayedSlide(HeroSlideViewModel? slide)
    {
        if (disposed || ReferenceEquals(displayedSlide, slide) && displayedSlide?.Id == slide?.Id) return;
        displayedSlide = slide;
        Restart(immediateActive: false);
    }

    /// <summary>用户鼠标移上或聚焦当前 Hero 时跳过 400ms 等待，立即开始完整预热当前项。</summary>
    internal void PrioritizeDisplayedSlide()
    {
        if (disposed || !active || displayedSlide is null) return;
        if (IsFresh(warmedMetadata, displayedSlide.Id) && IsFresh(warmedImages, displayedSlide.Id)) return;
        initialGatePassed = true;
        Restart(immediateActive: true);
    }

    internal void SetActive(bool value)
    {
        if (disposed || active == value) return;
        active = value;
        if (!active)
        {
            CancelRun();
            return;
        }
        Restart(immediateActive: false);
    }

    internal void ResetAccount()
    {
        CancelRun();
        warmedMetadata.Clear();
        warmedImages.Clear();
        cachedThumbs.Clear();
        slides = [];
        displayedSlide = null;
        initialGatePassed = false;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        active = false;
        CancelRun();
        warmedMetadata.Clear();
        warmedImages.Clear();
        cachedThumbs.Clear();
    }

    private void CancelRun()
    {
        runCts?.Cancel();
        runCts?.Dispose();
        runCts = null;
    }

    private void Restart(bool immediateActive)
    {
        CancelRun();
        if (disposed || !active || (displayedSlide is null && slides.Count == 0)) return;
        var cts = new CancellationTokenSource();
        runCts = cts;
        _ = RunAsync(cts, immediateActive);
    }

    private async Task RunAsync(CancellationTokenSource cts, bool immediateActive)
    {
        var token = cts.Token;
        try
        {
            if (!initialGatePassed)
            {
                await Task.Delay(InitialDelay, token);
                initialGatePassed = true;
            }
            else if (!immediateActive)
            {
                await Task.Delay(ActiveSlideDelay, token);
            }

            if (disposed || !active || token.IsCancellationRequested) return;

            var current = displayedSlide;
            if (current is not null)
                await WarmSlideAsync(current, includeImages: true, token);

            if (disposed || !active || token.IsCancellationRequested || slides.Count <= 1) return;

            await Task.Delay(BackgroundStartDelay, token);
            foreach (var other in OrderedOthers(current))
            {
                if (disposed || !active || token.IsCancellationRequested) return;
                if (IsFresh(warmedMetadata, other.Id)) continue;
                await WarmSlideAsync(other, includeImages: false, token);
                await Task.Delay(BackgroundGap, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            if (ReferenceEquals(runCts, cts))
            {
                runCts = null;
                cts.Dispose();
            }
        }
    }

    private IEnumerable<HeroSlideViewModel> OrderedOthers(HeroSlideViewModel? current)
    {
        if (slides.Count == 0) yield break;
        var start = 0;
        if (current is not null)
        {
            for (var i = 0; i < slides.Count; i++)
            {
                if (slides[i].Id == current.Id) { start = i; break; }
            }
        }
        for (var step = 1; step <= slides.Count; step++)
        {
            var candidate = slides[(start + step) % slides.Count];
            if (current is not null && candidate.Id == current.Id) continue;
            yield return candidate;
        }
    }

    private async Task WarmSlideAsync(HeroSlideViewModel slide, bool includeImages, CancellationToken token)
    {
        var needMeta = !IsFresh(warmedMetadata, slide.Id);
        var needImages = includeImages && !IsFresh(warmedImages, slide.Id);
        if (!needMeta && !needImages) return;

        if (needMeta)
        {
            var detailItem = await WarmQueryAsync(ct => library.ObserveDetail(slide.Id, ct), token);
            var thumbs = new List<(ImageRef Image, double DipWidth)>();

            var seriesId = slide.SeriesId ?? (detailItem?.Kind == MediaKind.Series ? detailItem.Id : detailItem?.SeriesId);
            if (!string.IsNullOrEmpty(seriesId))
            {
                var nextUp = await WarmQueryAsync(ct => library.ObserveNextUp(seriesId, ct), token);
                var seasons = await WarmQueryAsync(ct => library.ObserveSeasons(seriesId, ct), token);
                var seasonId = PickDefaultSeason(seasons, nextUp, detailItem);
                if (!string.IsNullOrEmpty(seasonId))
                {
                    var episodes = await WarmPagedAsync(ct => library.ObserveEpisodes(seasonId, 30, ct), token);
                    foreach (var ep in episodes)
                    {
                        if (thumbs.Count >= EpisodeThumbCount) break;
                        if (ImagePicker.Landscape(ep) is { } img) thumbs.Add((img, 300));
                    }
                }
            }
            else if (detailItem is not null && !detailItem.People.IsDefaultOrEmpty)
            {
                foreach (var person in detailItem.People)
                {
                    if (thumbs.Count >= PersonThumbCount) break;
                    if (person.Image is { } img) thumbs.Add((img, 132));
                }
            }

            cachedThumbs[slide.Id] = thumbs;
            warmedMetadata[slide.Id] = Environment.TickCount64;
        }

        if (needImages && !token.IsCancellationRequested && ImageLoader.Current is { } loader &&
            cachedThumbs.TryGetValue(slide.Id, out var list))
        {
            var scale = Math.Max(1.0, scaleProvider());
            foreach (var (image, dipWidth) in list)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await loader.LoadAsync(image, dipWidth, scale, ImagePriority.Prefetch, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception) { }
            }
            warmedImages[slide.Id] = Environment.TickCount64;
        }
    }

    private static string? PickDefaultSeason(ImmutableArray<SeasonInfo> seasons, MediaItem? nextUp, MediaItem? detail)
    {
        if (seasons.IsDefaultOrEmpty) return null;
        if (nextUp?.SeasonId is { } nextSeason && seasons.Any(s => s.Id == nextSeason)) return nextSeason;
        if (detail?.Kind == MediaKind.Season && seasons.Any(s => s.Id == detail.Id)) return detail.Id;
        return seasons[0].Id;
    }

    private static async Task<T?> WarmQueryAsync<T>(Func<CancellationToken, IQuery<T>> observe, CancellationToken token)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
        step.CancelAfter(StepTimeout);
        using var query = observe(step.Token);
        if (query.IsInitialized || query.Error is not null) return query.Current;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnUpdated(object? sender, EventArgs args)
        {
            if (query.IsInitialized || query.Error is not null) tcs.TrySetResult(true);
        }
        query.Updated += OnUpdated;
        try
        {
            if (query.IsInitialized || query.Error is not null) return query.Current;
            await tcs.Task.WaitAsync(step.Token);
            return query.Current;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return query.Current; }
        catch (AppException) { return default; }
        finally { query.Updated -= OnUpdated; }
    }

    private static async Task<ImmutableArray<MediaItem>> WarmPagedAsync(Func<CancellationToken, IPagedQuery<MediaItem>> observe, CancellationToken token)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
        step.CancelAfter(StepTimeout);
        using var query = observe(step.Token);
        if (query.IsInitialized || query.Error is not null) return query.Items.IsDefault ? [] : query.Items;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnUpdated(object? sender, EventArgs args)
        {
            if (query.IsInitialized || query.Error is not null) tcs.TrySetResult(true);
        }
        query.Updated += OnUpdated;
        try
        {
            if (query.IsInitialized || query.Error is not null) return query.Items.IsDefault ? [] : query.Items;
            await tcs.Task.WaitAsync(step.Token);
            return query.Items.IsDefault ? [] : query.Items;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return query.Items.IsDefault ? [] : query.Items; }
        catch (AppException) { return []; }
        finally { query.Updated -= OnUpdated; }
    }

    private static bool IsFresh(Dictionary<string, long> stamps, string id) =>
        stamps.TryGetValue(id, out var at) && Environment.TickCount64 - at < FreshWindow.TotalMilliseconds;
}
