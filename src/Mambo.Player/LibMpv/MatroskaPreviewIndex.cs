using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;

namespace Mambo.Player.LibMpv;

// Optional fast path for seekable Matroska with a single video track. libmpv still decodes the actual
// compressed picture. Unsupported layouts go to its normal demuxer, never an estimated byte position.
internal sealed class MatroskaPreviewIndex
{
    private readonly record struct Cue(long Time, long Cluster, int Relative);
    private readonly List<Cue> cues = [];
    private long track, scale = 1_000_000, cuesOffset, segment;
    private double durationTicks;
    private byte[] prefix = [];
    private const int MaxIndexBytes = 4 * 1024 * 1024;
    private const int FirstRange = 512 * 1024;
    private int pictureRange = FirstRange;
    private byte[] buffer = [];
    internal ReadOnlyMemory<byte> Prefix => prefix;

    private MatroskaPreviewIndex() { }

    internal static async Task<MatroskaPreviewIndex?> TryOpenAsync(PreviewRanges ranges, CancellationToken token)
    {
        ReadOnlySpan<byte> magic = [0x1a, 0x45, 0xdf, 0xa3];
        if (!ranges.Header.Span.StartsWith(magic)) return null;
        var index = new MatroskaPreviewIndex();
        if (!index.ReadHeader(ranges.Header.Span, ranges.Length)) return null;
        if (index.cuesOffset < ranges.Header.Length &&
            index.ReadCues(ranges.Header.Span[(int)index.cuesOffset..], ranges.Length)) return index;
        index.cues.Clear();

        // 大量字幕轨定位点可使 Cues 远大于一次 Range。先校验 EBML 声明长度，再分段补齐，
        // 不把半截索引当成缺失，也不让索引原文随播放条目常驻。
        using var response = await ranges.OpenAsync(index.cuesOffset, PreviewRanges.MaxRange, token).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        int size = PreviewRanges.Size(response);
        var head = new byte[Math.Min(12, size)]; // 4 字节 ID + 最长 8 字节 VINT
        await body.ReadExactlyAsync(head, token).ConfigureAwait(false);
        ReadOnlySpan<byte> tag = head;
        if (!Tag(ref tag, out var id, out var payload) || id != 0x1c53bb6b) return null;
        long length = head.Length - tag.Length + payload;
        if (length <= head.Length || length > MaxIndexBytes || length > ranges.Length - index.cuesOffset) return null;
        var bytes = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            head.CopyTo(bytes, 0);
            int first = Math.Min(size, (int)length);
            var read = body.ReadExactlyAsync(bytes.AsMemory(head.Length, first - head.Length), token);
            if (first == length) await read.ConfigureAwait(false);
            else
            {
                // 首段下载期间即可请求下一段；两者写入不重叠，全部完成后才能归还缓冲。
                await Task.WhenAll(read.AsTask(), ranges.ReadExactlyAsync(index.cuesOffset + first,
                    bytes.AsMemory(first, (int)length - first), size, token)).ConfigureAwait(false);
            }
            return index.ReadCues(bytes.AsSpan(0, (int)length), ranges.Length) ? index : null;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private bool ReadHeader(ReadOnlySpan<byte> input, long length)
    {
        var remaining = input;
        if (!Element(ref remaining, out var id, out _) || id != 0x1a45dfa3) return false;
        var ebml = input[..^remaining.Length];
        if (!Tag(ref remaining, out id, out _) || id != 0x18538067) return false;
        segment = input.Length - remaining.Length;
        ReadOnlySpan<byte> info = default, tracks = default;
        double duration = 0;
        while (!remaining.IsEmpty)
        {
            var start = remaining;
            if (!Element(ref remaining, out id, out var body)) break;
            if (id == 0x114d9b74) // SeekHead
            {
                while (Element(ref body, out var entry, out var seek))
                {
                    if (entry != 0x4dbb) continue;
                    long type = 0, offset = -1;
                    while (Element(ref seek, out var key, out var value))
                    {
                        if (key == 0x53ab) type = Number(value);
                        if (key == 0x53ac) offset = Number(value);
                    }
                    if (type == 0x1c53bb6b && offset > 0 && offset < length - segment) cuesOffset = segment + offset;
                }
            }
            else if (id == 0x1549a966) // Info
            {
                info = start[..^remaining.Length];
                while (Element(ref body, out var key, out var value))
                {
                    if (key == 0x2ad7b1) scale = Number(value);
                    if (key == 0x4489) duration = value.Length switch
                    {
                        4 => BinaryPrimitives.ReadSingleBigEndian(value),
                        8 => BinaryPrimitives.ReadDoubleBigEndian(value),
                        _ => 0,
                    };
                }
            }
            else if (id == 0x1654ae6b) // Tracks
            {
                tracks = start[..^remaining.Length];
                while (Element(ref body, out var entry, out var fields))
                {
                    if (entry != 0xae) continue;
                    long number = 0, type = 0;
                    while (Element(ref fields, out var key, out var value))
                    {
                        if (key == 0xd7) number = Number(value);
                        if (key == 0x83) type = Number(value);
                    }
                    if (type != 1) continue;
                    if (track != 0 || number <= 0) return false;
                    track = number;
                }
            }
            if (track != 0 && cuesOffset != 0 && !info.IsEmpty) break;
        }
        durationTicks = duration * scale / 100;
        if (track == 0 || cuesOffset == 0 || scale <= 0 || !double.IsFinite(durationTicks) || durationTicks <= 0) return false;
        // Reuse codec private data, colour metadata and display aspect. Only a single keyframe follows
        // this in-memory header; unknown-size Segment/Cluster terminate at the end of that block.
        prefix = [.. ebml, 0x18, 0x53, 0x80, 0x67, 0xff, .. info, .. tracks, 0x1f, 0x43, 0xb6, 0x75, 0xff, 0xe7, 0x81, 0];
        return true;
    }

    private bool ReadCues(ReadOnlySpan<byte> input, long length)
    {
        if (!Element(ref input, out var id, out var body) || id != 0x1c53bb6b) return false;
        while (!body.IsEmpty)
        {
            if (!Element(ref body, out id, out var point)) return false;
            if (id != 0xbb) continue;
            long time = -1;
            while (Element(ref point, out id, out var field))
            {
                if (id == 0xb3) time = Number(field);
                if (id != 0xb7) continue;
                long number = -1, cluster = -1, relative = -1;
                while (Element(ref field, out var key, out var value))
                {
                    if (key == 0xf7) number = Number(value);
                    if (key == 0xf1) cluster = Number(value);
                    if (key == 0xf0) relative = Number(value);
                }
                if (number != track) continue;
                if (cluster <= 0 || cluster >= length - segment || time < 0 || cues.Count > 0 && time <= cues[^1].Time)
                    return false;
                cues.Add(new(time, segment + cluster, relative is >= 0 and <= 64 * 1024 ? (int)relative : -1));
            }
        }
        return cues.Exists(static c => c.Relative >= 0);
    }

    // Matroska 的时间单位由纳秒比例指定，换算为 .NET 的 100ns 刻度。
    internal long SampleTicks(int cue) => (long)((Int128)cues[cue].Time * scale / 100);

    internal int At(long ticks)
    {
        if (ticks >= durationTicks - TimeSpan.TicksPerMillisecond * 100) return -1;
        double target = ticks * 100.0 / scale;
        int lo = 0, hi = cues.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (cues[mid].Time <= target) lo = mid + 1;
            else hi = mid;
        }
        // Don't substitute a distant picture from a sparse/incomplete index.
        return lo > 0 && cues[lo - 1].Relative >= 0 && (target - cues[lo - 1].Time) * scale <= 30_000_000_000d ? lo - 1 : -1;
    }

    internal async Task<ReadOnlyMemory<byte>> ReadFrameAsync(PreviewRanges ranges, int index, CancellationToken token)
    {
        var cue = cues[index];
        if (buffer.Length == 0) buffer = GC.AllocateUninitializedArray<byte>(FirstRange);
        int start, end, available;
        var response = await ranges.OpenAsync(cue.Cluster, pictureRange, token).ConfigureAwait(false);
        try
        {
            var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            int size = PreviewRanges.Size(response);
            int count = await body.ReadAtLeastAsync(buffer.AsMemory(0, size), Math.Min(cue.Relative + 40, size), cancellationToken: token)
                .ConfigureAwait(false);
            if (!FindBlock(buffer.AsSpan(0, count), cue, out start, out end) || end > ranges.Length - cue.Cluster) return default;
            available = Math.Min(end, size);
            if (count < available) await body.ReadExactlyAsync(buffer.AsMemory(count, available - count), token).ConfigureAwait(false);
            int consumed = Math.Max(count, available);
            if (consumed < size)
            {
                ranges.FinishRange(response, body, buffer.AsMemory(consumed, size - consumed));
                response = null; // The background read owns the response, never the bytes returned to libmpv.
            }
        }
        finally { response?.Dispose(); }
        // Large keyframes and servers that cap 206 responses: request only the missing part of this block.
        if (end > buffer.Length) Array.Resize(ref buffer, end);
        if (available < end)
            await ranges.ReadExactlyAsync(cue.Cluster + available, buffer.AsMemory(available, end - available),
                available < pictureRange ? available : PreviewRanges.MaxRange, token).ConfigureAwait(false);
        // 单个黑场的关键帧可能特别小。每次最多减半，避免恢复正常画面时为末尾几 KiB 再等一次往返。
        pictureRange = Math.Clamp(2 * end, Math.Max(pictureRange / 2, 128 * 1024), FirstRange);
        return buffer.AsMemory(start, end - start);
    }

    private bool FindBlock(Span<byte> input, Cue cue, out int start, out int end)
    {
        start = end = 0;
        ReadOnlySpan<byte> cluster = input;
        if (!Tag(ref cluster, out var id, out var size) || id != 0x1f43b675 || cluster.Length <= cue.Relative) return false;
        var fields = cluster[..cue.Relative];
        long time = -1;
        while (!fields.IsEmpty)
        {
            if (!Element(ref fields, out id, out var value)) return false;
            if (id == 0xe7) time = Number(value);
        }
        var block = cluster[cue.Relative..];
        start = input.Length - block.Length;
        if (!Tag(ref block, out id, out var blockSize) || id != 0xa3 || blockSize is < 5 or > 4 * PreviewRanges.MaxRange) return false;
        end = input.Length - block.Length + (int)blockSize;
        if (time < 0 || end - (input.Length - cluster.Length) > size || Vint(ref block, false) != track || block.Length < 3 ||
            end <= input.Length - block.Length + 3 || (block[2] & 0x86) != 0x80 ||
            time != cue.Time - BinaryPrimitives.ReadInt16BigEndian(block)) return false;
        // Rebase this independently decodable, unlaced SimpleBlock to the clip's time origin.
        BinaryPrimitives.WriteInt16BigEndian(input[^block.Length..], 0);
        return true;
    }

    private static long Number(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > 8 || bytes.Length == 8 && bytes[0] >= 128) return -1;
        long result = 0;
        foreach (byte value in bytes) result = (result << 8) | value;
        return result;
    }

    private static long Vint(ref ReadOnlySpan<byte> input, bool keepMarker)
    {
        if (input.IsEmpty || input[0] == 0) return -1;
        int width = BitOperations.LeadingZeroCount(input[0]) - 23;
        if (width > input.Length || keepMarker && width > 4) return -1;
        long value = keepMarker ? input[0] : input[0] & (0xff >> width);
        for (int i = 1; i < width; i++) value = (value << 8) | input[i];
        input = input[width..];
        return value;
    }

    private static bool Tag(ref ReadOnlySpan<byte> input, out long id, out long size)
    {
        id = Vint(ref input, true);
        size = Vint(ref input, false);
        return id > 0 && size >= 0;
    }

    private static bool Element(ref ReadOnlySpan<byte> input, out long id, out ReadOnlySpan<byte> body)
    {
        body = default;
        if (!Tag(ref input, out id, out var size) || size > input.Length) return false;
        body = input[..(int)size];
        input = input[(int)size..];
        return true;
    }
}
