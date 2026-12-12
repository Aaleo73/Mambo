using Mambo.Core.Contracts;
using Mambo.Core.Networking;

namespace Mambo.Core.Playback;

public sealed partial class PlaybackSession
{
    internal PlaybackTimelineReader? TimelineReader { private get; set; }
    private CancellationTokenSource? timelineLoad;

    private void StartTimeline(LoadedEntry entry)
    {
        timelineLoad = CancellationTokenSource.CreateLinkedTokenSource(account.Token, lifetime.Token);
        var token = timelineLoad.Token;
        StartFramePreview(entry, token);
        if (TimelineReader is not { } reader || entry.Candidate?.Url.Address.IsFile == true) return;
        var itemId = entry.Prepared.Entry.ItemId;
        var source = entry.Candidate?.Candidate.MediaSource;
        var multipleSources = entry.Prepared.PlaybackInfo.MediaSources is { Length: > 1 };
        if (!multipleSources || source?.Chapters is { Length: > 0 })
            background.Add(LoadPartAsync(() => reader.ChaptersAsync(account, itemId, source?.Chapters, multipleSources, token)));
        var sourceId = EmbyMapper.Identity(source?.Id);
        // 单版本可用 Emby 的默认预览集；多版本缺 ID 时不能拿另一剪辑的画面冒充。
        if (sourceId is not null || entry.Prepared.PlaybackInfo.MediaSources is { Length: 1 })
            background.Add(LoadPartAsync(() => reader.ThumbnailsAsync(account, itemId, sourceId, token)));

        async Task LoadPartAsync(Func<Task<PlaybackTimeline>> fetch)
        {
            // 即使返回同步命中的资料，也不在播放命令通道上解析、排序时间轴。
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                token.ThrowIfCancellationRequested();
                var part = await fetch().ConfigureAwait(false);
                if (token.IsCancellationRequested || part.Chapters.IsEmpty && part.Thumbnails.IsEmpty) return;
                Post(() =>
                {
                    if (!token.IsCancellationRequested && active == entry && !entry.Ended && !closing)
                        Update(snapshot with { Timeline = snapshot.Timeline.Merge(part) });
                    return Task.CompletedTask;
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (AppException) { /* 无权限、未生成或无法读取的资料不影响播放和另一组时间点。 */ }
        }
    }

    private void ClearTimeline()
    {
        Volatile.Write(ref previewFrames, null);
        if (timelineLoad is { } load)
        {
            timelineLoad = null;
            load.Cancel();
            load.Dispose();
        }
        if (!ReferenceEquals(snapshot.Timeline, PlaybackTimeline.Empty)) Update(snapshot with { Timeline = PlaybackTimeline.Empty });
    }
}
