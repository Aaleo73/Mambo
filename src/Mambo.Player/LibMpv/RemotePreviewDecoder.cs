using Mambo.Core.Contracts;
using Mambo.Core.Playback;

namespace Mambo.Player.LibMpv;

// Requests are serialized per playback entry. Only the general path retains a native decoder between reads.
internal sealed class RemotePreviewDecoder(ResolvedPlaybackUrl source) : IPlaybackPreviewDecoder, IIndexedPlaybackPreview
{
    private readonly PreviewRanges ranges = new(source);
    private MatroskaPreviewIndex? index;
    private MpvPreviewDecoder? general;
    // 往回拖动通常落在不同的秒数、相同的关键帧。按索引位置复用，不猜测相邻画面是否相同。
    private readonly PlaybackPreviewFrame?[] recent = new PlaybackPreviewFrame?[8];
    private int next;
    private bool indexChecked;
    private bool disposed;

    public bool HasIndex => index is not null;

    public PlaybackPreviewLookup LookupFrame(long positionTicks)
    {
        // At 只读定位表，沿用解码时的缺口、片尾和稀疏索引限制。绝不等待网络线程。
        var table = Volatile.Read(ref index);
        if (table is null) return default;
        int cue = table.At(positionTicks);
        if (cue < 0) return default;
        var sampleTicks = table.SampleTicks(cue);
        for (int i = 0; i < recent.Length; i++)
        {
            var frame = Volatile.Read(ref recent[i]);
            if (frame?.SampleId == cue) return new(cue, frame, sampleTicks);
        }
        return new(cue, null, sampleTicks);
    }

    public Task PrepareIndexAsync(CancellationToken cancellationToken) => ReadAsync(null, cancellationToken);

    public Task<PlaybackPreviewFrame?> GetFrameAsync(long positionTicks, CancellationToken cancellationToken) =>
        ReadAsync(positionTicks, cancellationToken);

    private async Task<PlaybackPreviewFrame?> ReadAsync(long? position, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (position < 0 || position is null && indexChecked) return null;
        ranges.BeginRequest();
        if (general is not null && position is long target)
            return await general.GetFrameAsync(target, cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        try
        {
            if (!indexChecked)
            {
                if (ranges.Header.IsEmpty) await ranges.ReadHeaderAsync(token).ConfigureAwait(false);
                var opened = await MatroskaPreviewIndex.TryOpenAsync(ranges, token).ConfigureAwait(false);
                Volatile.Write(ref index, opened);
                indexChecked = true;
            }
            if (position is not long positionTicks) return null;
            if (index is null)
            {
                // No usable index: retain the authenticated header and reuse the normal seekable decoder.
                general = new(source, new MpvPreviewStream(ranges));
                return await general.GetFrameAsync(positionTicks, token).ConfigureAwait(false);
            }

            var sample = LookupFrame(positionTicks);
            if (sample.Frame is not null) return sample.Frame;
            if (sample.SampleId is int cue)
            {
                var frame = await DecodeCueAsync(index, cue, token).ConfigureAwait(false);
                if (frame is not null)
                {
                    Volatile.Write(ref recent[next], frame);
                    next = (next + 1) % recent.Length;
                    return frame;
                }
            }
            // A position that requires normal seeking (e.g. EOF) must not disable the index for later requests.
            await using var fallback = new MpvPreviewDecoder(source, new MpvPreviewStream(ranges));
            return await fallback.GetFrameAsync(positionTicks, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or FormatException or ArgumentException)
        {
            // Never expose response data, URLs or headers as a playback error.
            return null;
        }
    }

    private async Task<PlaybackPreviewFrame?> DecodeCueAsync(MatroskaPreviewIndex video, int cue, CancellationToken token)
    {
        var block = await video.ReadFrameAsync(ranges, cue, token).ConfigureAwait(false);
        if (block.IsEmpty) return null;
        // The stream borrows the reusable compressed buffer until mpv_terminate_destroy completes.
        await using var single = new MpvPreviewDecoder(source, new MpvPreviewStream(video.Prefix, block), cue, video.SampleTicks(cue));
        return await single.GetFrameAsync(0, token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        Volatile.Write(ref index, null);
        Array.Clear(recent);
        try
        {
            if (general is not null) await general.DisposeAsync().ConfigureAwait(false);
        }
        finally { await ranges.DisposeAsync().ConfigureAwait(false); }
    }
}
