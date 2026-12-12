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
            Console.WriteLine("5,000 项增量分页和最近播放移除回滚通过，追加期间已有卡片遍历次数为 0。");
            return 0;
        }
        catch (Exception error)
        {
            // All inputs and assertions in this diagnostic are synthetic.
            Console.Error.WriteLine($"卡片分页检查失败（{error.GetType().Name}）：{error.Message}");
            return 1;
        }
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
