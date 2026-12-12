namespace Mambo.Core.Contracts;

/// <summary>紧密排列的 BGRA8 不透明视频帧；像素只驻留在内存中，不含片源或账号信息。</summary>
public sealed class PlaybackPreviewFrame(int width, int height, ReadOnlyMemory<byte> pixels)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public ReadOnlyMemory<byte> Pixels { get; } = pixels;
}

/// <summary>内置会话的按需取帧能力；不会改变播放状态。片源不可寻址或代次已过期时返回 null。</summary>
public interface IPlaybackFramePreview
{
    Task<PlaybackPreviewFrame?> GetFrameAsync(long entryGeneration, long positionTicks, CancellationToken cancellationToken);
}
