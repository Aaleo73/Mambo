namespace Mambo.Core.Contracts;

/// <summary>紧密排列的 BGRA8 不透明视频帧；像素只驻留在内存中，不含片源或账号信息。</summary>
public sealed class PlaybackPreviewFrame(int width, int height, ReadOnlyMemory<byte> pixels)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public ReadOnlyMemory<byte> Pixels { get; } = pixels;

    /// <summary>已验证的取样标识，只在当前播放条目内有效。普通定位没有标识，不能推断覆盖范围。</summary>
    public int? SampleId { get; init; }
    /// <summary>取样在原视频时间轴上的位置，用于阻止跨章节复用。</summary>
    public long? SampleTicks { get; init; }
}

/// <summary>同一取样覆盖的所有位置共用标识；像素尚未解码或已被逐出时仍可命中界面位图。</summary>
public readonly record struct PlaybackPreviewLookup(int? SampleId, PlaybackPreviewFrame? Frame, long? SampleTicks = null);

/// <summary>内置会话的按需取帧能力；不会改变播放状态。片源不可寻址或代次已过期时返回 null。</summary>
public interface IPlaybackFramePreview
{
    /// <summary>当前条目是否允许独立取帧；不打开视频，也不保证远端支持随机读取。</summary>
    bool CanPreviewFrames(long entryGeneration);
    /// <summary>只查询当前条目的内存，不启动请求、不等待正在进行的取帧。</summary>
    PlaybackPreviewLookup LookupFrame(long entryGeneration, long positionTicks);
    Task<PlaybackPreviewFrame?> GetFrameAsync(long entryGeneration, long positionTicks, CancellationToken cancellationToken);
}
