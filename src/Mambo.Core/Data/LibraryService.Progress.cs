using Mambo.Core.Contracts;
using Mambo.Core.Networking;
using Mambo.Core.Session;

namespace Mambo.Core.Data;

public sealed partial class LibraryService
{
    // 同一条目的新通知或清除操作作废旧的详情回读。只保留在途的标记，不保存用户的观看历史。
    private readonly object progressGate = new();
    private readonly Dictionary<(AccountSession Account, string Id), object> progressReads = [];
    private AccountSession? queuedResume;

    private void Stopped(PlaybackStopped message)
    {
        if (accounts.Current is not { } account) return;
        lock (progressGate)
        {
            if (account.Token.IsCancellationRequested || lifetime.IsCancellationRequested) return;
            if (!message.IsConfirmed)
            {
                // 停止记录可能还在发件箱，旧的服务端进度不能当成本次停播的结果。
                // 只取消旧停播触发的回读，保留用户打开详情页的首个请求。
                if (progressReads.ContainsKey((account, message.ItemId))) CancelRead(account, message.ItemId);
                return;
            }
            Start(() => ReadProgressAsync(account, message.ItemId, message));
            cache.InvalidateResume(account);
            if (message.RefreshMissingParents)
            {
                // 同一轮离线补发可能连续确认多条记录，合并列表请求。条目详情仍独立回读。
                if (ReferenceEquals(queuedResume, account)) return;
                queuedResume = account;
                if (!scheduler.TryEnqueue(() => RefreshQueuedResume(account))) queuedResume = null;
            }
            else Start(() => RefreshResumeListsAsync(account));
        }
    }

    private void CancelRead(AccountSession account, string id)
    {
        progressReads.Remove((account, id));
        cache.Invalidate(key => key.Scope == account.Scope && key.Kind == "detail" && key.Args == id, refresh: false);
    }

    private async Task ReadProgressAsync(AccountSession account, string id, PlaybackStopped? stopped)
    {
        var request = new object();
        progressReads[(account, id)] = request;
        try
        {
            using var scope = Scope(account, CancellationToken.None);
            UserDataState? confirmed = null;
            var item = await cache.ReloadDetailAsync(account, id,
                token => FetchDetailAsync(account, id, RequestPriority.Foreground, token),
                token => FetchDetailAsync(account, id, RequestPriority.Visible, data => confirmed = data, token),
                scope.Token).ConfigureAwait(false);
            lock (progressGate)
            {
                if (scope.IsCancellationRequested || progressReads.GetValueOrDefault((account, id)) != request) return;
                if (item is not null && confirmed is not null) ApplyProgress(account, new(id, confirmed));
                if (stopped is not null)
                {
                    var series = stopped.SeriesId ?? item?.SeriesId;
                    var unknown = stopped.RefreshMissingParents && item?.Kind is not (MediaKind.Movie or MediaKind.Video);
                    RefreshParents(account, id, series, unknown, unknown && stopped.SeasonId is null && item?.SeasonId is null);
                }
            }
        }
        finally
        {
            lock (progressGate)
                if (progressReads.GetValueOrDefault((account, id)) == request) progressReads.Remove((account, id));
        }
    }

    private Task InvalidateResumeAsync(AccountSession account, string itemId)
    {
        lock (progressGate)
        {
            if (account.Token.IsCancellationRequested || lifetime.IsCancellationRequested) return Task.CompletedTask;
            var previous = cache.FindItem(account, itemId);
            CancelRead(account, itemId);
            ApplyProgress(account, new(itemId, null));
            cache.Invalidate(key => key.Scope == account.Scope && key.Kind == "detail" && key.Args == itemId);
            RefreshParents(account, itemId, previous?.SeriesId, previous is null || previous.Kind == MediaKind.Episode, false);
            cache.InvalidateResume(account);
            return RefreshResumeListsAsync(account);
        }
    }

    private void RefreshParents(AccountSession account, string id, string? series, bool unknown, bool refreshSeasons)
    {
        // 搜索会把单集折叠成剧。剧级已看状态应由服务器计算，不复制单集的时间点。
        if (series is not null && series != id)
            Start(() => ReadProgressAsync(account, series, null));
        cache.Invalidate(key => key.Scope == account.Scope && (key.Kind == "nextup" &&
            (series is null ? unknown : key.Args == series) || refreshSeasons && key.Kind == "episodes"));
    }

    private void RefreshQueuedResume(AccountSession account)
    {
        lock (progressGate)
        {
            if (!ReferenceEquals(queuedResume, account)) return;
            queuedResume = null;
            if (!account.Token.IsCancellationRequested && !lifetime.IsCancellationRequested)
                Start(() => RefreshResumeListsAsync(account));
        }
    }

    private Task RefreshResumeListsAsync(AccountSession account)
    {
        queuedResume = null;
        Observation[] active;
        lock (gate) active = observations.Where(item => ReferenceEquals(item.Account, account) &&
            item.Kind is "continue" or "recent").ToArray();
        return Task.WhenAll(active.Select(item => AwaitAsync(item.RefreshTrackedAsync)));
    }

    private void ApplyProgress(AccountSession account, MediaProgress progress)
    {
        cache.UpdateProgress(account, progress);
        Observation[] active;
        lock (gate)
        {
            if (disposed || !ReferenceEquals(account, accounts.Current)) return;
            foreach (var scan in scans.Values) scan.UpdateProgress(progress);
            active = observations.Where(item => ReferenceEquals(item.Account, account)).ToArray();
        }
        foreach (var item in active) item.UpdateProgress(progress);
    }
}
