using Mambo.Core.Contracts;

namespace Mambo.Core.Playback;

public sealed partial class PlaybackSession
{
    public Task SelectSecondarySubtitleAsync(string? trackId, long expectedEntryGeneration, CancellationToken cancellationToken = default) =>
        Command(() => SetSecondarySubtitleAsync(trackId, expectedEntryGeneration), cancellationToken);

    private async Task SetSecondarySubtitleAsync(string? trackId, long generation)
    {
        var entry = RequireSubtitleEntry(generation);
        var previous = snapshot.SecondarySubtitle;
        if (trackId is not null && (trackId == snapshot.SelectedSubtitleTrackId ||
            !entry.SubtitleTracks.Any(track => track.Id == trackId && track.CanBeSecondarySubtitle)))
            throw new AppException(new(AppErrorKind.Player, "playback.secondary_subtitle_unavailable",
                "请选择一条与主字幕不同的 SRT 或 VTT 文本字幕。", false));
        if (previous?.TrackId == trackId) return;

        // 关闭后重新启用时，在新轨出现前复位上次的调整。换轨保留位置，单独归零校时。
        if (previous is null)
        {
            await SetAsync("secondary-sub-pos", new MpvValue.Number(0)).ConfigureAwait(false);
            RequireSubtitleEntry(generation);
            await SetAsync("secondary-sub-delay", new MpvValue.Number(0)).ConfigureAwait(false);
            RequireSubtitleEntry(generation);
        }
        await SetAsync("secondary-sid", new MpvValue.Text(trackId ?? "no")).ConfigureAwait(false);
        RequireSubtitleEntry(generation);
        var selected = trackId is null ? null : new SecondarySubtitle(trackId, previous?.TopPercent ?? 0, previous?.DelayTenths ?? 0);
        Update(snapshot with { SecondarySubtitle = selected });
        if (selected is { DelayTenths: not 0 })
            await AdjustSecondaryAsync(SecondarySubtitleAdjustment.ResetDelay, generation, selected.TrackId).ConfigureAwait(false);
    }

    public Task AdjustSecondarySubtitleAsync(SecondarySubtitleAdjustment adjustment, long expectedEntryGeneration, string expectedTrackId,
        CancellationToken cancellationToken = default) =>
        Command(() => AdjustSecondaryAsync(adjustment, expectedEntryGeneration, expectedTrackId), cancellationToken);

    private async Task AdjustSecondaryAsync(SecondarySubtitleAdjustment adjustment, long generation, string expectedTrackId)
    {
        RequireSubtitleEntry(generation);
        if (snapshot.SecondarySubtitle is not { } current || current.TrackId != expectedTrackId)
            throw new AppException(new(AppErrorKind.Player, "playback.subtitle_stale", "副字幕已改变，请重新调整。", false));
        // 连续点击在会话队列内累加，不能按界面可能滞后的快照计算下一步。
        var next = adjustment switch
        {
            SecondarySubtitleAdjustment.MoveUp => current with { TopPercent = Math.Max(0, current.TopPercent - 5) },
            SecondarySubtitleAdjustment.MoveDown => current with { TopPercent = Math.Min(40, current.TopPercent + 5) },
            SecondarySubtitleAdjustment.ResetPosition => current with { TopPercent = 0 },
            SecondarySubtitleAdjustment.Earlier => current with { DelayTenths = Math.Max(-600, current.DelayTenths - 1) },
            SecondarySubtitleAdjustment.Later => current with { DelayTenths = Math.Min(600, current.DelayTenths + 1) },
            SecondarySubtitleAdjustment.ResetDelay => current with { DelayTenths = 0 },
            _ => throw InvalidCommand(),
        };
        if (next == current) return;
        if (next.TopPercent != current.TopPercent)
            await SetAsync("secondary-sub-pos", new MpvValue.Number(next.TopPercent)).ConfigureAwait(false);
        else
            await SetAsync("secondary-sub-delay", new MpvValue.Number(next.DelayTenths / 10d)).ConfigureAwait(false);
        RequireSubtitleEntry(generation);
        Update(snapshot with { SecondarySubtitle = next });
    }
}
