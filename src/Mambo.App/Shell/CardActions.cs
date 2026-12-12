using Mambo.Core.Contracts;

namespace Mambo.App.Shell;

/// <summary>卡片的共用动作；卡片在 XAML 模板里创建，无法注入服务，经 Current 取得。</summary>
public sealed class CardActions
{
    private readonly Navigator navigator;
    private readonly ILibraryService library;
    private readonly PlaybackLauncher launcher;
    private readonly ToastService toasts;
    private readonly HashSet<string> removing = new(StringComparer.Ordinal);

    public CardActions(Navigator navigator, ILibraryService library, PlaybackLauncher launcher, ToastService toasts)
    {
        this.navigator = navigator;
        this.library = library;
        this.launcher = launcher;
        this.toasts = toasts;
        Current = this;
    }

    public static CardActions? Current { get; private set; }

    /// <summary>卡片退场动画完成后触发，让首页最近播放行与最近播放页同步平滑移出该项。</summary>
    public event Action<string>? RecentRemovedOptimistically;

    /// <summary>服务端移除失败时触发，通知视图刷新恢复条目。</summary>
    public event Action<string>? RecentRemoveReverted;

    public bool IsRemovingRecent(string itemId) => removing.Contains(itemId);

    public void NotifyOptimisticRemoval(string itemId)
    {
        if (!string.IsNullOrEmpty(itemId)) RecentRemovedOptimistically?.Invoke(itemId);
    }

    public void Open(string itemId) => navigator.Navigate(Route.Detail(itemId));

    /// <summary>卡片悬停 300ms 后预热详情（后台优先级，失败不通知界面）。</summary>
    public void Prefetch(string itemId) => library.PrefetchDetail(itemId);

    public Task PlayAsync(string itemId, long? startTicks = null) => launcher.PlayAsync(itemId, startTicks);

    public Task PlayAsync(MediaItem item, long? startTicks = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var isEpisodic = item.Kind is MediaKind.Series or MediaKind.Season or MediaKind.Episode
            || !string.IsNullOrEmpty(item.SeriesId);
        var entry = PlaybackLaunchHint.FromMediaItem(item);
        return launcher.PlayAsync(item.Id, startTicks, new PlaybackLaunchHint(item.Id, isEpisodic, entry));
    }

    /// <summary>清除条目的续播进度，使其从最近播放移出；同一条目在途请求自动去重。</summary>
    public async Task<bool> RemoveFromRecentAsync(string itemId)
    {
        if (string.IsNullOrEmpty(itemId) || !removing.Add(itemId)) return false;
        var succeeded = false;
        try
        {
            await library.RemoveFromRecentAsync(itemId);
            succeeded = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (AppException error)
        {
            toasts.Show(ToastKind.Error, $"移除最近播放失败：{error.Error.Message}");
            return false;
        }
        finally
        {
            removing.Remove(itemId);
            if (!succeeded) RecentRemoveReverted?.Invoke(itemId);
        }
    }
}
