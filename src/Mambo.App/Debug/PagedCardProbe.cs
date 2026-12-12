using System.Collections.Immutable;
using System.Globalization;
using Mambo.App.Composition;
using Mambo.App.Shell;
using Mambo.App.ViewModels;
using Mambo.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Mambo.App.Debug;

internal static class PagedCardProbe
{
    public const string Argument = "--check-paged-cards";

    public static int RunHeadless()
    {
        try
        {
            VerifyUpdates();
            VerifyLargeLibrary();
            VerifyRecentRollback();
            VerifyPlaybackRetries();
            PlayerControlsSmoke.VerifyEpisodeProjection();
            VerifySeasonAndSubtitlePreferences();
            Console.WriteLine("5,000 项增量分页、最近播放回滚、播放重试、切季和字幕字体检查通过，追加期间已有卡片遍历次数为 0。");
            return 0;
        }
        catch (Exception error)
        {
            // All inputs and assertions in this diagnostic are synthetic.
            Console.Error.WriteLine($"卡片分页检查失败（{error.GetType().Name}）：{error.Message}");
            return 1;
        }
    }

    private static void VerifySeasonAndSubtitlePreferences()
    {
        var entry = new MediaItem("first", "第一集", MediaKind.Episode) { SeasonId = "one" };
        var next = entry with { Id = "next", SeasonId = "two" };
        if (DetailViewModel.PlaybackTarget(entry, null, "one") != entry ||
            DetailViewModel.PlaybackTarget(entry, null, "two") is not null ||
            DetailViewModel.PlaybackTarget(entry, entry, "two") is not null ||
            DetailViewModel.PlaybackTarget(entry, next, "two") != next)
            throw new InvalidOperationException("切季后仍可能播放入口集。");

        const string saved = "原字体";
        var fonts = SubtitleControlsViewModel.ReadFonts(static () =>
        {
            System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(unchecked((int)0x80004005), -1);
            return [];
        }, out var failed);
        if (!failed || SubtitleControlsViewModel.FontForSave([], "MiSans", saved) != saved ||
            SubtitleControlsViewModel.FontForSave(fonts, saved, saved) != saved ||
            SubtitleControlsViewModel.FontForSave(fonts, "MiSans", saved) != "MiSans")
            throw new InvalidOperationException("系统字体读取失败后误改字幕偏好。");
        fonts = SubtitleControlsViewModel.ReadFonts(static () => ["MiSans", "可选字体"], out failed);
        if (failed || fonts.Count != 2 || SubtitleControlsViewModel.FontForSave(fonts, saved, saved) != saved ||
            SubtitleControlsViewModel.FontForSave(fonts, "可选字体", saved) != "可选字体")
            throw new InvalidOperationException("缺少字体时未保留原设置或无法主动替换。");
    }

    private static void VerifyPlaybackRetries()
    {
        using var toasts = new ToastService();
        var attempts = 0;
        toasts.Show(ToastKind.Info, "全局通知");
        var previous = toasts.AccountGeneration;
        toasts.ShowPlaybackError(previous, "旧会话", () => attempts++);
        var stale = toasts.Items[^1];
        toasts.ResetAccount();
        stale.Action?.Invoke();
        toasts.ShowPlaybackError(previous, "迟到的错误", () => attempts++);
        if (attempts != 0 || toasts.Items.Single().Text != "全局通知")
            throw new InvalidOperationException("换账号后仍能重试旧播放，或误清全局通知。");
        toasts.ShowPlaybackError(toasts.AccountGeneration, "当前会话", () => attempts++);
        toasts.Invoke(toasts.Items[^1]);
        if (attempts != 1) throw new InvalidOperationException("新账号不能重试播放。");
    }

    public static void VerifyUpdates()
    {
        var scheduler = new QueuedScheduler();
        using var query = new MotionPagedQuery<MediaItem>(scheduler);
        using var cards = new PagedCards(query, CardContext.Library, landscape: false);
        var shifts = 0;
        cards.BeforeItemsShift += () => shifts++;
        var first = new MediaItem("a", "第一项", MediaKind.Movie);
        var second = new MediaItem("b", "第二项", MediaKind.Movie);
        var third = new MediaItem("c", "第三项", MediaKind.Movie);
        query.Complete([first, first], hasMore: true);
        scheduler.Drain();
        var firstCard = cards.Items.Single();

        _ = query.LoadMoreAsync();
        scheduler.Drain();
        if (!cards.IsLoadingMore || cards.CreatedCardCount != 1 || cards.ExistingCardsInspected != 0)
            throw new InvalidOperationException("单独的分页状态变化重新遍历或创建了卡片。");
        // Both data updates land before the next UI notification.
        query.Complete([first, second], hasMore: true);
        _ = query.LoadMoreAsync();
        query.Complete([third], hasMore: false);
        scheduler.Drain();
        if (cards.Items.Count != 3 || cards.CreatedCardCount != 3 || cards.ExistingCardsInspected != 0 || cards.Items[0] != firstCard)
            throw new InvalidOperationException("追加页重复投影了已有条目。");
        if (shifts != 0) throw new InvalidOperationException("追加页触发了补位动画。");

        _ = query.RefreshAsync();
        query.Complete([third, first, second with { Name = "新标题" }]);
        scheduler.Drain();
        if (cards.Items[0].Id != third.Id || cards.Items[1] != firstCard || cards.Items[2].Title != "新标题")
            throw new InvalidOperationException("等长刷新未保留已有卡片或更新标题。");
        if (shifts != 1) throw new InvalidOperationException("重排旧卡片没有捕获一次布局。");

        var newest = new MediaItem("d", "新增项", MediaKind.Movie);
        var refreshed = ImmutableArray.Create(newest, third, second, first);
        _ = query.RefreshAsync();
        query.Complete(refreshed);
        scheduler.Drain();
        if (shifts != 2 || cards.Items[0].Id != newest.Id || cards.Items[^1] != firstCard)
            throw new InvalidOperationException("同一批次的前插与重排没有共用一次补位。");
        _ = query.RefreshAsync();
        query.Complete(refreshed);
        scheduler.Drain();
        if (shifts != 2) throw new InvalidOperationException("未改变次序的刷新重复触发了补位。");
    }

    private static void VerifyLargeLibrary()
    {
        const int total = 5000;
        const int pageSize = 60;
        var scheduler = new QueuedScheduler();
        using var query = new MotionPagedQuery<MediaItem>(scheduler);
        using var cards = new PagedCards(query, CardContext.Library, landscape: false);
        for (var offset = 0; offset < total; offset += pageSize)
        {
            _ = query.LoadMoreAsync();
            scheduler.Drain();
            var count = Math.Min(pageSize, total - offset);
            var page = ImmutableArray.CreateBuilder<MediaItem>(count);
            for (var index = offset; index < offset + count; index++)
            {
                var id = index.ToString(CultureInfo.InvariantCulture);
                page.Add(new MediaItem(id, id, MediaKind.Movie));
            }
            query.Complete(page.MoveToImmutable(), offset + count < total, total);
            scheduler.Drain();
        }
        if (cards.Items.Count != total || cards.HasMore || cards.CreatedCardCount != total || cards.ExistingCardsInspected != 0)
            throw new InvalidOperationException($"预期 5,000 张卡片各投影一次，实际投影 {cards.CreatedCardCount} 次，遍历旧卡片 {cards.ExistingCardsInspected} 次。");

        var first = cards.Items[0];
        var last = cards.Items[^1];
        var shifts = 0;
        cards.BeforeItemsShift += () => shifts++;
        const int changed = 4088;
        var progressed = query.Items[changed] with
        {
            RunTimeTicks = TimeSpan.FromHours(2).Ticks,
            UserData = new(TimeSpan.FromSeconds(2).Ticks),
        };
        var patched = query.Items.SetItem(changed, progressed);
        _ = query.RefreshAsync();
        query.Complete(patched, hasMore: false, total);
        scheduler.Drain();
        if (cards.Items.Count != total || cards.CreatedCardCount != total + 1 || shifts != 0 ||
            cards.Items[0] != first || cards.Items[^1] != last || !cards.Items[changed].HasProgress)
            throw new InvalidOperationException("深分页进度更新重建了其他卡片、移动了条目或漏掉了短进度。");

        var pageOne = query.Items[..pageSize];
        var pageTwo = query.Items[pageSize..(pageSize * 2)];
        _ = query.RefreshAsync();
        query.Complete(pageOne, hasMore: true, total);
        scheduler.Drain();
        _ = query.LoadMoreAsync();
        query.Complete(pageTwo, hasMore: true, total);
        scheduler.Drain();
        if (cards.Items.Count != pageSize * 2 || !ReferenceEquals(cards.Items[0], first) ||
            cards.Items[pageSize].Id != pageTwo[0].Id || cards.Items[^1].Id != pageTwo[^1].Id)
            throw new InvalidOperationException("深滚后刷新没有保留首卡或重新加载第二页。");
    }

    private static void VerifyRecentRollback()
    {
        var scheduler = new QueuedScheduler();
        using var services = new ServiceCollection().AddBackendServices(fake: true, scheduler).AddUiServices().BuildServiceProvider();
        using var library = new MotionLibraryFixture(services.GetRequiredService<ILibraryService>(), scheduler);
        var actions = new CardActions(services.GetRequiredService<Navigator>(), library,
            services.GetRequiredService<PlaybackLauncher>(), services.GetRequiredService<ToastService>());
        using var query = new MotionPagedQuery<MediaItem>(scheduler);
        using var cards = new PagedCards(query, CardContext.ContinueWatching, landscape: true);
        var first = new MediaItem("a", "第一项", MediaKind.Movie);
        var second = new MediaItem("b", "第二项", MediaKind.Movie);
        var third = new MediaItem("c", "第三项", MediaKind.Movie);
        query.Complete([first, second], hasMore: true);
        scheduler.Drain();
        var retainedCard = cards.Items[1];

        var removal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        library.PendingRecentRemoval = removal.Task;
        var removing = actions.RemoveFromRecentAsync(first.Id);
        actions.NotifyOptimisticRemoval(first.Id);
        _ = query.LoadMoreAsync();
        query.Complete([first, third]);
        scheduler.Drain();
        if (!actions.IsRemovingRecent(first.Id) || cards.Items.Count != 2 || cards.Items[0] != retainedCard || cards.Items[1].Id != third.Id)
            throw new InvalidOperationException("乐观移除期间新增页重新插入了待移除卡片。");

        removal.SetException(new AppException(new AppError(AppErrorKind.Network, ErrorCodes.NetworkUnavailable, "合成移除失败。", true)));
        if (removing.GetAwaiter().GetResult() || query.RefreshCount != 1 ||
            cards.Items.Count != 3 || cards.Items[0].Id != first.Id || cards.Items[1] != retainedCard)
            throw new InvalidOperationException("移除失败后没有原地恢复卡片或刷新观察。");
        query.Complete([first, second, third]);
        scheduler.Drain();
        if (cards.Items.Count != 3 || cards.Items[0].Id != first.Id || cards.Items[1] != retainedCard || cards.Items[2].Id != third.Id)
            throw new InvalidOperationException("移除回滚后的刷新改变了卡片顺序或重复添加条目。");
    }

    private sealed class QueuedScheduler : IUiScheduler
    {
        private readonly Queue<Action> callbacks = new();
        public bool TryEnqueue(Action callback) { callbacks.Enqueue(callback); return true; }
        public void Drain() { while (callbacks.TryDequeue(out var callback)) callback(); }
    }
}
