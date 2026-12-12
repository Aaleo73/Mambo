using System.Collections.Immutable;
using Mambo.Core.Contracts;
using Mambo.Core.Networking;
using Mambo.Core.Session;

namespace Mambo.Core.Playback;

internal sealed class PlaybackTimelineReader(EmbyApi api, RequestScheduler? scheduler)
{
    public async Task<PlaybackTimeline> ChaptersAsync(AccountSession account, string itemId, EmbyChapter?[]? sourceChapters,
        bool multipleSources, CancellationToken token)
    {
        var selected = MapChapters(itemId, sourceChapters, itemImages: !multipleSources);
        // 条目级章节与图片未标识剪辑版本，不能拿默认版本覆盖当前片源的内封章节。
        if (!selected.Chapters.IsEmpty || multipleSources) return selected;
        var response = await FetchAsync(ct => api.ChaptersAsync(account, itemId, ct), token).ConfigureAwait(false);
        return MapChapters(itemId, response.Chapters, itemImages: true);
    }

    private static PlaybackTimeline MapChapters(string itemId, EmbyChapter?[]? chapters, bool itemImages)
    {
        if (chapters is not { Length: > 0 }) return PlaybackTimeline.Empty;
        var result = ImmutableArray.CreateBuilder<PlaybackChapter>(chapters.Length);
        for (var index = 0; index < chapters.Length; index++)
        {
            if (chapters[index] is not { StartPositionTicks: long start } chapter || start < 0) continue;
            var name = EmbyMapper.Identity(chapter.Name)?.Trim() ?? $"第 {index + 1} 章";
            var tag = itemImages ? EmbyMapper.Identity(chapter.ImageTag) : null;
            result.Add(new(start, name, tag is null ? null : new(itemId, ImageKind.Chapter, tag, index)));
        }
        // 普通章节名、默认版本的图片和单独的结束点均不构成可安全跳过的片头。
        long? Marker(string type)
        {
            long? ticks = null;
            foreach (var chapter in chapters)
            {
                if (!string.Equals(chapter?.MarkerType, type, StringComparison.OrdinalIgnoreCase)) continue;
                if (ticks is not null || chapter?.StartPositionTicks is not (>= 0)) return null;
                ticks = chapter.StartPositionTicks;
            }
            return ticks;
        }
        var startTicks = Marker("IntroStart");
        var endTicks = Marker("IntroEnd");
        var credits = Marker("CreditsStart");
        return new(result.DrainToImmutable(), [])
        {
            Intro = startTicks is { } begin && endTicks is { } end && begin < end &&
                (credits is null || end <= credits) ? new(begin, end) : null,
            CreditsStartTicks = credits is > 0 ? credits : null,
        };
    }

    public async Task<PlaybackTimeline> ThumbnailsAsync(AccountSession account, string itemId, string? sourceId, CancellationToken token)
    {
        var response = await FetchAsync(ct => api.ThumbnailSetAsync(account, itemId, sourceId, ct), token).ConfigureAwait(false);
        if (response.Thumbnails is not { Length: > 0 } thumbnails) return PlaybackTimeline.Empty;
        var result = ImmutableArray.CreateBuilder<PlaybackThumbnail>(thumbnails.Length);
        foreach (var thumbnail in thumbnails)
        {
            if (thumbnail?.PositionTicks is not long start || start < 0) continue;
            result.Add(new(start, new(itemId, ImageKind.Thumbnail, EmbyMapper.Identity(thumbnail.ImageTag))
                { PositionTicks = start, MediaSourceId = sourceId }));
        }
        return new([], result.DrainToImmutable());
    }

    private Task<T> FetchAsync<T>(Func<CancellationToken, Task<T>> fetch, CancellationToken token) =>
        scheduler is null ? fetch(token) : scheduler.RunAsync(fetch, RequestPriority.Background, scopeToken: token);
}
