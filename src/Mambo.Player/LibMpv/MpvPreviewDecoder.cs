using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Mambo.Core.Contracts;
using Mambo.Core.Playback;

namespace Mambo.Player.LibMpv;

/// <summary>One paused, offscreen player, created on first read. Session owner serializes reads and disposal.</summary>
internal sealed unsafe class MpvPreviewDecoder(ResolvedPlaybackUrl source, MpvPreviewStream? stream = null,
    int? sampleId = null, long? sampleTicks = null) : IPlaybackPreviewDecoder
{
    private const int MaxSide = 320;
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(8);
    private enum Phase { New, FileLoaded, Seek, Restart, Ready, Failed }
    private MpvHandle? handle;
    private Phase phase;
    private ulong commandId;
    private bool disposed;

    private static readonly (string Name, string Value)[] Options =
    [
        ("config", "no"), ("load-scripts", "no"), ("ytdl", "no"), ("terminal", "no"), ("msg-level", "all=no"),
        ("input-default-bindings", "no"), ("media-controls", "no"), ("osc", "no"), ("osd-level", "0"),
        ("pause", "yes"), ("idle", "yes"), ("keep-open", "yes"), ("force-window", "no"),
        // 单张预览用帧内并行。帧间并行会等后续压缩帧到齐才交付第一帧，远程片源还要多读一段。
        ("vo", "null"), ("hwdec", "no"), ("vd-lavc-threads", "3"), ("vd-lavc-o", "max_pixels=40000000,thread_type=slice"),
        ("aid", "no"), ("ao", "null"), ("sid", "no"), ("sub-auto", "no"), ("audio-display", "no"),
        ("autoload-files", "no"), ("access-references", "no"), ("demuxer", "lavf"),
        ("cache", "no"), ("demuxer-readahead-secs", "0"), ("demuxer-max-bytes", "2MiB"),
        ("demuxer-max-back-bytes", "0"), ("demuxer-lavf-probesize", "524288"), ("demuxer-lavf-analyzeduration", "0.3"),
        ("hr-seek", "no"),
        // mpv 0.41 screenshot-sw reads vo_get_current_frame(), including on vo=null. Downscale
        // *before* the VO, with square pixels, so screenshot-raw never converts a full-sized frame.
        ("vf", "lavfi=[scale=320:320:force_original_aspect_ratio=decrease:reset_sar=1:flags=fast_bilinear]"),
        ("screenshot-sw", "yes"),
    ];

    public Task<PlaybackPreviewFrame?> GetFrameAsync(long positionTicks, CancellationToken cancellationToken) =>
        Task.Run(() => GetFrame(positionTicks, cancellationToken), cancellationToken);

    private PlaybackPreviewFrame? GetFrame(long ticks, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        token.ThrowIfCancellationRequested();
        if (ticks < 0 || phase == Phase.Failed) return null;
        var started = Stopwatch.GetTimestamp();
        var opening = phase == Phase.New;
        if (opening)
        {
            if (!Open(ticks)) { phase = Phase.Failed; return null; }
        }

        // If a caller canceled in the middle of opening/seeking, finish consuming that operation's
        // events first. A command reply alone does not mean that the VO has the requested frame.
        if (!WaitForRestart(started, token)) return null;
        var duration = Number("duration");
        if (!(duration > 0 && double.IsFinite(duration))) return null;
        // 网络片源按关键帧预览，不为一张小图下载、解码整段 4K GOP。打开时已经直接定位到悬停点。
        if (!opening || source.Address.IsFile || ticks >= duration * TimeSpan.TicksPerSecond)
        {
            var target = Math.Min(ticks / (double)TimeSpan.TicksPerSecond, Math.Max(0, duration - 0.001));
            var mode = source.Address.IsFile || target >= duration - .1 ? "absolute+exact" : "absolute+keyframes";
            token.ThrowIfCancellationRequested();
            if (!Command([new MpvValue.Text("seek"), new MpvValue.Number(target), new MpvValue.Text(mode)])) return null;
            phase = Phase.Seek;
            if (!WaitForRestart(started, token)) return null;
        }
        // Also guard against a rejected or bypassed filter. Check display dimensions, which govern
        // mpv's software screenshot allocation (not merely the coded width/height or returned blob).
        if (Number("dwidth") is not (>= 1 and <= MaxSide) || Number("dheight") is not (>= 1 and <= MaxSide)) return null;
        token.ThrowIfCancellationRequested();
        // 单帧内存流已重置到零，沿用原索引时间。普通定位读取暂停后实际到达的位置。
        var position = sampleTicks;
        if (position is null)
        {
            var seconds = Number("time-pos");
            if (seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds) position = TimeSpan.FromSeconds(seconds).Ticks;
        }
        if (!Command([new MpvValue.Text("screenshot-raw"), new MpvValue.Text("video"), new MpvValue.Text("bgra")])) return null;
        while (Next(started, token, out var current))
        {
            if (current.Id == MpvEventId.CommandReply && current.ReplyUserData == commandId)
            {
                if (current.Error < 0 || current.Data == 0 || stream?.Failed == true) return null;
                var frame = CopyFrame(*(MpvNode*)current.Data, position);
                token.ThrowIfCancellationRequested();
                return frame;
            }
        }
        return null;
    }

    private bool Open(long ticks)
    {
        var address = source.Address;
        if (stream is null && (!address.IsAbsoluteUri || !address.IsFile)) return false;
        // This factory belongs to an already initialized LibMpvEngine: the pinned resolver is in place.
        handle = new MpvHandle();
        if (handle.IsInvalid) return false;
        foreach (var (name, value) in Options)
            if (LibMpvNative.mpv_set_option_string(handle, name, value) < 0) return false;
        // 纯内存流只含一帧，不需要后台预读或再探测容器。
        if (stream?.SingleFrame == true && (LibMpvNative.mpv_set_option_string(handle, "demuxer-thread", "no") < 0 ||
            LibMpvNative.mpv_set_option_string(handle, "demuxer-lavf-format", "matroska") < 0)) return false;
        if (!address.IsFile && ticks > 0 && LibMpvNative.mpv_set_option_string(handle, "start",
            TimeSpan.FromTicks(ticks).TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)) < 0) return false;
        if (LibMpvNative.mpv_initialize(handle) < 0) return false;
        if (stream is not null && stream.Register(handle) < 0) return false;
        phase = Phase.FileLoaded;
        return Command([new MpvValue.Text("loadfile"), new MpvValue.Text(address.IsFile ? address.LocalPath : MpvPreviewStream.Resource)]);
    }

    private bool Command(MpvValue?[] arguments)
    {
        using var builder = new MpvNodeBuilder();
        var node = builder.Build(new MpvValue.Array(arguments));
        return LibMpvNative.mpv_command_node_async(handle!, ++commandId, ref node) >= 0;
    }

    private double Number(string property)
    {
        double value;
        return LibMpvNative.mpv_get_property(handle!, property, MpvFormat.Double, &value) < 0 ? double.NaN : value;
    }

    private bool WaitForRestart(long started, CancellationToken token)
    {
        while (phase != Phase.Ready)
        {
            if (!Next(started, token, out var current)) return false;
            if (current.Id == MpvEventId.CommandReply && current.ReplyUserData == commandId && current.Error < 0)
            {
                phase = Phase.Failed;
                return false;
            }
            if ((phase == Phase.FileLoaded && current.Id == MpvEventId.FileLoaded) ||
                (phase == Phase.Seek && current.Id == MpvEventId.Seek)) phase = Phase.Restart;
            else if (phase == Phase.Restart && current.Id == MpvEventId.PlaybackRestart) phase = Phase.Ready;
        }
        return true;
    }

    private bool Next(long started, CancellationToken token, out MpvEvent current)
    {
        token.ThrowIfCancellationRequested();
        current = default;
        if (phase == Phase.Failed || stream?.Failed == true || Stopwatch.GetElapsedTime(started) >= WaitLimit) return false;
        current = *(MpvEvent*)LibMpvNative.mpv_wait_event(handle!, 0.025);
        if (current.Id is not (MpvEventId.EndFile or MpvEventId.Shutdown or MpvEventId.QueueOverflow)) return true;
        phase = Phase.Failed;
        return false;
    }

    private PlaybackPreviewFrame? CopyFrame(MpvNode result, long? position)
    {
        if (result.Format != MpvFormat.NodeMap || result.Pointer == 0) return null;
        var fields = (MpvNodeList*)result.Pointer;
        long width = 0, height = 0, stride = 0;
        MpvByteArray* bytes = null;
        if (fields->Count != 5) return null;
        for (var i = 0; i < fields->Count; i++)
        {
            var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(((byte**)fields->Keys)[i]);
            var value = ((MpvNode*)fields->Values)[i];
            if (value.Format == MpvFormat.Int64)
            {
                if (name.SequenceEqual("w"u8)) width = value.Int64;
                else if (name.SequenceEqual("h"u8)) height = value.Int64;
                else if (name.SequenceEqual("stride"u8)) stride = value.Int64;
            }
            else if (value.Format == MpvFormat.ByteArray && name.SequenceEqual("data"u8)) bytes = (MpvByteArray*)value.Pointer;
        }
        if (width is < 1 or > MaxSide || height is < 1 or > MaxSide || stride < width * 4 || stride > MaxSide * 4 + 256 ||
            bytes == null || bytes->Data == 0 || bytes->Size < (nuint)(height * stride)) return null;
        var rowSize = (int)width * 4;
        var pixels = GC.AllocateUninitializedArray<byte>(rowSize * (int)height);
        for (var y = 0; y < height; y++)
            new ReadOnlySpan<byte>((byte*)bytes->Data + y * stride, rowSize).CopyTo(pixels.AsSpan(y * rowSize));
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        return new((int)width, (int)height, pixels) { SampleId = sampleId, SampleTicks = position };
    }

    public ValueTask DisposeAsync()
    {
        if (disposed) return ValueTask.CompletedTask;
        disposed = true;
        if (handle is null)
        {
            stream?.Dispose();
            return ValueTask.CompletedTask;
        }
        stream?.Cancel();
        return new(Task.Run(() =>
        {
            try { handle.Dispose(); }
            finally { stream?.Dispose(); }
        }));
    }
}
