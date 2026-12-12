using System.Globalization;
using Mambo.Core.Contracts;

namespace Mambo.Core.Playback;

public sealed partial class PlaybackSession
{
    private PendingSeek? pendingSeek;
    private ITimer? seekTimeout;

    public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) =>
        SeekAsync(position, Snapshot.EntryGeneration, cancellationToken);

    public Task SeekAsync(TimeSpan position, long expectedEntryGeneration, CancellationToken cancellationToken = default) => Command(async () =>
    {
        if (position < TimeSpan.Zero) throw InvalidCommand();
        if (active is not { Confirmed: true, Ended: false } entry || entry.Generation != expectedEntryGeneration ||
            snapshot.Phase != PlayerPhase.Playing || switching || !IsNativeEntryCurrent(entry))
            throw new AppException(new(AppErrorKind.Player, ErrorCodes.PlaybackBusy, "当前无法跳转，请稍后重试。", true));

        // seekable=false 仍可能命中解复用缓存。命令应答仅表示已排队，拖动目标由界面预览。
        await EngineRequired.CommandAsync(new[] { "seek", position.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture), "absolute" },
            lifetime.Token).ConfigureAwait(false);
        CancelPendingSeek();
        var seek = new PendingSeek(position.Ticks, entry.PositionTicks);
        pendingSeek = seek;
        seekTimeout = clock.CreateTimer(_ => Post(() =>
        {
            // 连续拖动或换集时，旧计时器的回调可能已经入队。
            if (ReferenceEquals(pendingSeek, seek)) FinishSeek(entry, seek);
            return Task.CompletedTask;
        }), null, TimeSpan.FromMilliseconds(1200), Timeout.InfiniteTimeSpan);
        Update(snapshot with { IsSeeking = true });
        Progress("TimeUpdate");
    }, cancellationToken);

    private void AcceptPosition(long ticks)
    {
        // mpv 在 SEEK 到 PLAYBACK_RESTART 之间可能用 last_seek_pts 暂代尚未解码的播放位置。
        if (active is not { Loaded: true, Ended: false, NativeSeeking: false } entry) return;
        var landed = entry.AwaitingSeekPosition && ticks != entry.PositionTicks;
        entry.AwaitingSeekPosition = false;
        entry.PositionTicks = ticks;
        // 允许实际落在目标附近的帧。上次请求的迟到落点只更新实播位置，不能结束新请求。
        if (pendingSeek is { } seek && Math.Abs(ticks - seek.TargetTicks) <= 2 * TimeSpan.TicksPerSecond)
            FinishSeek(entry, seek);
        else
        {
            Update(snapshot with { PositionTicks = ticks }, throttle: !landed);
            // 原生控制或慢流可能在界面等待超时后才完成跳转。
            if (landed && pendingSeek is null) Progress("TimeUpdate");
        }
    }

    private void FinishSeek(LoadedEntry entry, PendingSeek seek)
    {
        CancelPendingSeek();
        Update(snapshot with { PositionTicks = entry.PositionTicks, IsSeeking = false });
        if (entry.PositionTicks != seek.InitialTicks) Progress("TimeUpdate");
    }

    private void CancelPendingSeek()
    {
        seekTimeout?.Dispose();
        seekTimeout = null;
        pendingSeek = null;
    }

    private sealed record PendingSeek(long TargetTicks, long InitialTicks);

    private sealed partial class LoadedEntry
    {
        public bool NativeSeeking { get; set; }
        public bool AwaitingSeekPosition { get; set; }
        public bool? Seekable { get; set; }
        public bool? PartiallySeekable { get; set; }
    }
}
