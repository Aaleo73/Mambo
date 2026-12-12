using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Mambo.Player.LibMpv;

/// <summary>One seekable input: either a bounded network stream or a single in-memory keyframe.</summary>
internal sealed class MpvPreviewStream : IDisposable
{
    internal const string Protocol = "mambopreview";
    internal const string Resource = Protocol + "://video";
    private const int MinimumRead = 16 * 1024;
    private const int ProbeBytes = 256 * 1024;
    private readonly PreviewRanges? ranges;
    private readonly ReadOnlyMemory<byte> head, block;
    private readonly long length;
    private Window? tail, data, current;
    private readonly CancellationTokenSource lifetime = new();
    private GCHandle cookie;
    private int opened;
    private volatile bool failed;
    internal bool Failed => failed;
    internal bool SingleFrame => ranges is null;
    // Only the native stream reader changes the following fields.
    private long position;
    private int contiguousBytes;
    private HttpResponseMessage? rangeResponse;

    internal MpvPreviewStream(PreviewRanges ranges)
    {
        this.ranges = ranges;
        head = ranges.Header;
        length = ranges.Length;
    }

    internal MpvPreviewStream(ReadOnlyMemory<byte> head, ReadOnlyMemory<byte> block)
    {
        this.head = head;
        this.block = block;
        length = head.Length + block.Length;
    }

    private sealed class Window(int capacity)
    {
        internal readonly byte[] Bytes = GC.AllocateUninitializedArray<byte>(capacity);
        internal long Start;
        internal int Available, Expected;
        internal bool Contains(long offset, int size) => (ulong)(offset - Start) < (uint)size;
        internal bool Has(long offset) => Contains(offset, Available);
    }

    internal unsafe int Register(MpvHandle handle)
    {
        cookie = GCHandle.Alloc(this);
        return LibMpvNative.mpv_stream_cb_add_ro(handle, Protocol, GCHandle.ToIntPtr(cookie), &Open);
    }

    internal void Cancel() => lifetime.Cancel();
    // The decoder calls this only after mpv_terminate_destroy, when no native callback can still run.
    public void Dispose()
    {
        if (cookie.IsAllocated) cookie.Free();
        rangeResponse?.Dispose();
        lifetime.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct Callbacks
    {
        public nint Cookie;
        public delegate* unmanaged[Cdecl]<nint, byte*, ulong, long> Read;
        public delegate* unmanaged[Cdecl]<nint, long, long> Seek;
        public delegate* unmanaged[Cdecl]<nint, long> Size;
        public delegate* unmanaged[Cdecl]<nint, void> Close;
        public delegate* unmanaged[Cdecl]<nint, void> Cancel;
    }

    private static MpvPreviewStream State(nint handle) => (MpvPreviewStream)GCHandle.FromIntPtr(handle).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Open(nint cookie, byte* uri, Callbacks* info)
    {
        var state = State(cookie);
        if (!MemoryMarshal.CreateReadOnlySpanFromNullTerminated(uri).SequenceEqual("mambopreview://video"u8) ||
            Interlocked.Exchange(ref state.opened, 1) != 0) return -13; // MPV_ERROR_LOADING_FAILED
        *info = new() { Cookie = cookie, Read = &Read, Seek = &Seek, Size = &Size, Close = &Close, Cancel = &CancelStream };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe long Read(nint cookie, byte* target, ulong count)
    {
        var state = State(cookie);
        if (state.position >= state.length) return 0;
        ReadOnlySpan<byte> bytes;
        if (state.position < state.head.Length) bytes = state.head.Span[(int)state.position..];
        else if (state.ranges is null) bytes = state.block.Span[((int)state.position - state.head.Length)..];
        else
        {
            var window = state.CachedWindow();
            if (window is null)
            {
                if (!state.FetchPage()) return -1;
                window = state.current!;
            }
            bytes = window.Bytes.AsSpan(0, window.Available)[(int)(state.position - window.Start)..];
        }
        var copied = (int)Math.Min(count, (ulong)bytes.Length);
        bytes[..copied].CopyTo(new Span<byte>(target, copied));
        state.position += copied;
        return copied;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Seek(nint cookie, long offset)
    {
        var state = State(cookie);
        if (offset < 0 || offset > state.length) return -1;
        state.position = offset;
        return offset;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Size(nint cookie) => State(cookie).length;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Close(nint cookie) { } // No per-open resource; registration owns the single stream.

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CancelStream(nint cookie) => _ = State(cookie).lifetime.CancelAsync();

    private Window? CachedWindow() => tail?.Has(position) == true ? tail : data?.Has(position) == true ? data : null;

    private bool FetchPage()
    {
        try
        {
            if (!failed && !lifetime.IsCancellationRequested && FetchPageAsync().GetAwaiter().GetResult()) return true;
        }
        // Stream failures are represented by the C ABI return code, never an exception or an address.
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or
            FormatException or InvalidOperationException or ArgumentException) { }
        // A demuxer can turn a read error into early EOF and present the last frame it happened to
        // decode. Such a frame is not evidence that the target was reached.
        failed = true;
        rangeResponse?.Dispose();
        rangeResponse = null;
        return false;
    }

    private async Task<bool> FetchPageAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var token = timeout.Token;
        if (rangeResponse is null || !current!.Contains(position, current.Expected))
        {
            bool sequential = current is not null && position == current.Start + current.Available;
            int size = sequential || contiguousBytes > ProbeBytes ? PreviewRanges.MaxRange : ProbeBytes;
            if (!sequential) contiguousBytes = 0;
            int tailSize = (int)Math.Min(length, Math.Clamp(length / 32768, MinimumRead, 512 * 1024));
            if (tail is null && position >= length - tailSize)
            {
                tail = new(tailSize);
                await OpenRangeAsync(tail, length - tailSize, tailSize, token).ConfigureAwait(false);
            }
            // A valid partial response may cover less than requested, including a short tail read.
            if (rangeResponse is null || !current!.Contains(position, current.Expected))
            {
                data ??= new(PreviewRanges.MaxRange);
                await OpenRangeAsync(data, position, size, token).ConfigureAwait(false);
            }
        }

        var window = current!;
        var stream = await rangeResponse!.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        int remaining = window.Expected - window.Available;
        // 尽早把可用字节交给解复用器；已取过的范围内前跳、后退均不重开 HTTP 请求。
        int minimum = Math.Min(remaining, Math.Max(MinimumRead, (int)(position - window.Start) + 1 - window.Available));
        int count = await stream.ReadAtLeastAsync(window.Bytes.AsMemory(window.Available, remaining), minimum,
            cancellationToken: token).ConfigureAwait(false);
        window.Available += count;
        contiguousBytes = Math.Min(PreviewRanges.MaxRange, contiguousBytes + count);
        if (window.Available == window.Expected)
        {
            rangeResponse.Dispose();
            rangeResponse = null;
        }
        return true;
    }

    private async Task OpenRangeAsync(Window destination, long start, int size, CancellationToken token)
    {
        rangeResponse?.Dispose();
        rangeResponse = await ranges!.OpenAsync(start, size, token).ConfigureAwait(false);
        destination.Start = start;
        destination.Available = 0;
        destination.Expected = PreviewRanges.Size(rangeResponse);
        current = destination;
    }
}
