using Mambo.Core.Contracts;

namespace Mambo.Core.Playback;

/// <summary>为已选片源创建独立的静音预览解码器，不复用正在播放的引擎或其命令通道。</summary>
public interface IPlaybackPreviewEngine
{
    IPlaybackPreviewDecoder CreatePreviewDecoder(ResolvedPlaybackUrl source);
}

/// <summary>可预读容器索引的远程片源。准备阶段不解码，成功后仅保留当前条目的索引和取样缓存，无常驻原生播放器。</summary>
public interface IIndexedPlaybackPreview
{
    bool HasIndex { get; }
    Task PrepareIndexAsync(CancellationToken cancellationToken);
    /// <summary>可与后台取帧并行；只读已发布的索引和不可变像素。</summary>
    PlaybackPreviewLookup LookupFrame(long positionTicks);
}

public interface IPlaybackPreviewDecoder : IAsyncDisposable
{
    /// <summary>调用由会话串行化。允许取消后继续取帧；末尾等于片长时应取最后一个可解码位置。</summary>
    Task<PlaybackPreviewFrame?> GetFrameAsync(long positionTicks, CancellationToken cancellationToken);
}
