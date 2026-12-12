using Mambo.Core.Contracts;
using Mambo.Core.Playback;

namespace Mambo.Player.LibMpv;

// Owned by a single playback entry. The session serializes requests and releases it on idle or close.
internal sealed class RemotePreviewDecoder(ResolvedPlaybackUrl source) : IPlaybackPreviewDecoder
{
    private readonly PreviewRanges ranges = new(source);
    private MatroskaPreviewIndex? index;
    private MpvPreviewDecoder? general;
    private int previous = -1;
    private PlaybackPreviewFrame? cached;
    private bool disposed;

    public async Task<PlaybackPreviewFrame?> GetFrameAsync(long positionTicks, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (positionTicks < 0) return null;
        ranges.BeginRequest();
        if (general is not null) return await general.GetFrameAsync(positionTicks, cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        try
        {
            if (ranges.Header.IsEmpty) await ranges.ReadHeaderAsync(token).ConfigureAwait(false);
            index ??= await MatroskaPreviewIndex.TryOpenAsync(ranges, token).ConfigureAwait(false);
            if (index is null)
            {
                // No usable index: retain the authenticated header and reuse the normal seekable decoder.
                general = new(source, new MpvPreviewStream(ranges));
                return await general.GetFrameAsync(positionTicks, token).ConfigureAwait(false);
            }

            var cue = index.At(positionTicks);
            if (cue >= 0)
            {
                if (cue == previous) return cached;
                var frame = await DecodeCueAsync(index, cue, token).ConfigureAwait(false);
                if (frame is not null)
                {
                    previous = cue;
                    return cached = frame;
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
        await using var single = new MpvPreviewDecoder(source, new MpvPreviewStream(video.Prefix, block));
        return await single.GetFrameAsync(0, token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        index = null;
        cached = null;
        try
        {
            if (general is not null) await general.DisposeAsync().ConfigureAwait(false);
        }
        finally { await ranges.DisposeAsync().ConfigureAwait(false); }
    }
}
