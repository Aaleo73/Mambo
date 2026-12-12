using Mambo.Core.Contracts;

namespace Mambo.Core.Playback;

/// <summary>为已选片源创建独立的静音预览解码器，不复用正在播放的引擎或其命令通道。</summary>
public interface IPlaybackPreviewEngine
{
    IPlaybackPreviewDecoder CreatePreviewDecoder(ResolvedPlaybackUrl source);
}

public interface IPlaybackPreviewDecoder : IAsyncDisposable
{
    /// <summary>调用由会话串行化。允许取消后继续取帧；末尾等于片长时应取最后一个可解码位置。</summary>
    Task<PlaybackPreviewFrame?> GetFrameAsync(long positionTicks, CancellationToken cancellationToken);
}
