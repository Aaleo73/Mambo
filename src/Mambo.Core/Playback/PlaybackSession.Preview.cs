using System.Threading.Channels;
using Mambo.Core.Contracts;

namespace Mambo.Core.Playback;

public sealed partial class PlaybackSession : IPlaybackFramePreview
{
    private FrameRequests? previewFrames;

    public bool CanPreviewFrames(long entryGeneration) => Volatile.Read(ref previewFrames)?.Generation == entryGeneration;

    public PlaybackPreviewLookup LookupFrame(long entryGeneration, long positionTicks)
    {
        var requests = Volatile.Read(ref previewFrames);
        if (requests is null || requests.Generation != entryGeneration || positionTicks < 0) return default;
        var sample = requests.LookupFrame(positionTicks);
        return ReferenceEquals(Volatile.Read(ref previewFrames), requests) ? sample : default;
    }

    public async Task<PlaybackPreviewFrame?> GetFrameAsync(long entryGeneration, long positionTicks, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requests = Volatile.Read(ref previewFrames);
        if (requests is null || requests.Generation != entryGeneration || positionTicks < 0) return null;
        if (requests.LookupFrame(positionTicks).Frame is { } cached)
            return ReferenceEquals(Volatile.Read(ref previewFrames), requests) ? cached : null;
        var request = new FrameRequest(positionTicks, cancellationToken);
        if (!requests.Queue.Writer.TryWrite(request)) return null;
        requests.RequestIndex();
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
        var container = candidate.Candidate.MediaSource.Container;
        var requests = new FrameRequests(entry.Generation, !candidate.Url.Address.IsFile &&
            (string.Equals(container, "mkv", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(container, "webm", StringComparison.OrdinalIgnoreCase)));
        Track(background, requests.RunAsync(provider, candidate.Url, clock, token));
        Volatile.Write(ref previewFrames, requests);
    }

    private sealed class FrameRequest(long positionTicks, CancellationToken token)
    {
        public long PositionTicks { get; } = positionTicks;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<PlaybackPreviewFrame?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // 独立于播放命令通道。只保留正在解码的位置和最新的等待位置，指针离开后也不会常驻第二个解码器。
    private sealed class FrameRequests(long generation, bool canIndex)
    {
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(20);
        // 预览集确实缺失或用户先悬停，任一个到达即可启动。同一条目只准备一次，
        // 不把准备任务排进单槽位置队列，避免覆盖用户最新的取帧请求。
        private readonly TaskCompletionSource? indexRequested = canIndex ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        public void RequestIndex() => indexRequested?.TrySetResult();
        private IIndexedPlaybackPreview? readyIndex;
        public PlaybackPreviewLookup LookupFrame(long ticks) => Volatile.Read(ref readyIndex)?.LookupFrame(ticks) ?? default;

        public long Generation { get; } = generation;
        public Channel<FrameRequest> Queue { get; } = Channel.CreateBounded<FrameRequest>(
            new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
            static dropped => dropped.Result.TrySetResult(null));

        public async Task RunAsync(IPlaybackPreviewEngine provider, ResolvedPlaybackUrl source, TimeProvider clock, CancellationToken token)
        {
            IPlaybackPreviewDecoder? decoder = null;
            try
            {
                if (indexRequested is not null)
                {
                    await indexRequested.Task.WaitAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        decoder = provider.CreatePreviewDecoder(source);
                        if (decoder is IIndexedPlaybackPreview indexed)
                        {
                            await indexed.PrepareIndexAsync(token).ConfigureAwait(false);
                            if (indexed.HasIndex) Volatile.Write(ref readyIndex, indexed);
                        }
                    }
                    catch (Exception error) when (IsPreviewFailure(error)) { /* 悬停时仍可走普通取帧。 */ }
                }
                while (!token.IsCancellationRequested)
                {
                    FrameRequest request;
                    // 索引路径每次只在内存中解码一帧；不要在用户两次悬停之间反复下载同一份索引。
                    if (decoder is null or IIndexedPlaybackPreview { HasIndex: true })
                        request = await Queue.Reader.ReadAsync(token).ConfigureAwait(false);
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
                        // 容器未知或预读未成功时，首次实际取帧也可能建立索引。
                        if (readyIndex is null && decoder is IIndexedPlaybackPreview { HasIndex: true } indexed)
                            Volatile.Write(ref readyIndex, indexed);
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
