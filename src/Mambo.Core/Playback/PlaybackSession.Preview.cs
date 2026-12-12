using System.Threading.Channels;
using Mambo.Core.Contracts;

namespace Mambo.Core.Playback;

public sealed partial class PlaybackSession : IPlaybackFramePreview
{
    private FrameRequests? previewFrames;

    public async Task<PlaybackPreviewFrame?> GetFrameAsync(long entryGeneration, long positionTicks, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requests = Volatile.Read(ref previewFrames);
        if (requests is null || requests.Generation != entryGeneration || positionTicks < 0) return null;
        var request = new FrameRequest(positionTicks, cancellationToken);
        if (!requests.Queue.Writer.TryWrite(request)) return null;
        var frame = await request.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return ReferenceEquals(Volatile.Read(ref previewFrames), requests) ? frame : null;
    }

    private void StartFramePreview(LoadedEntry entry, CancellationToken token)
    {
        // 只复用主播放已经选定并完成重定向的直连片源，不新建播放会话、转码任务或直播连接。
        if (engine is not IPlaybackPreviewEngine provider || entry.Candidate is not { } candidate ||
            candidate.Candidate.PlayMethod is not ("DirectPlay" or "DirectStream") ||
            !string.IsNullOrEmpty(candidate.Candidate.MediaSource.LiveStreamId)) return;
        var requests = new FrameRequests(entry.Generation);
        background.Add(requests.RunAsync(provider, candidate.Url, clock, token));
        Volatile.Write(ref previewFrames, requests);
    }

    private sealed class FrameRequest(long positionTicks, CancellationToken token)
    {
        public long PositionTicks { get; } = positionTicks;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<PlaybackPreviewFrame?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // 独立于播放命令通道。只保留正在解码的位置和最新的等待位置，指针离开后也不会常驻第二个解码器。
    private sealed class FrameRequests(long generation)
    {
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(20);
        public long Generation { get; } = generation;
        public Channel<FrameRequest> Queue { get; } = Channel.CreateBounded<FrameRequest>(
            new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
            static dropped => dropped.Result.TrySetResult(null));

        public async Task RunAsync(IPlaybackPreviewEngine provider, ResolvedPlaybackUrl source, TimeProvider clock, CancellationToken token)
        {
            IPlaybackPreviewDecoder? decoder = null;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    FrameRequest request;
                    if (decoder is null) request = await Queue.Reader.ReadAsync(token).ConfigureAwait(false);
                    else
                    {
                        using var idle = new CancellationTokenSource(IdleTimeout, clock);
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, idle.Token);
                        try { request = await Queue.Reader.ReadAsync(wait.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (idle.IsCancellationRequested)
                        {
                            await ReleaseAsync(decoder).ConfigureAwait(false);
                            decoder = null;
                            continue;
                        }
                    }
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(token, request.Token);
                    PlaybackPreviewFrame? frame = null;
                    try
                    {
                        read.Token.ThrowIfCancellationRequested();
                        decoder ??= provider.CreatePreviewDecoder(source);
                        frame = await decoder.GetFrameAsync(request.PositionTicks, read.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (read.IsCancellationRequested) { }
                    catch (Exception error) when (IsPreviewFailure(error)) { /* 可选预览失败不能中断播放。 */ }
                    finally { request.Result.TrySetResult(read.IsCancellationRequested ? null : frame); }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                Queue.Writer.TryComplete();
                while (Queue.Reader.TryRead(out var request)) request.Result.TrySetResult(null);
                if (decoder is not null) await ReleaseAsync(decoder).ConfigureAwait(false);
            }
        }

        private static bool IsPreviewFailure(Exception error) => error is AppException or InvalidOperationException or TimeoutException
            or IOException or HttpRequestException;

        private static async ValueTask ReleaseAsync(IPlaybackPreviewDecoder decoder)
        {
            try { await decoder.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (IsPreviewFailure(error)) { }
        }
    }
}
