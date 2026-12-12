using System.Net;
using System.Net.Http.Headers;
using Mambo.Core.Playback;

namespace Mambo.Player.LibMpv;

// Both the indexed and general demux paths use the same resolved address, credentials and per-hover budget.
internal sealed class PreviewRanges(ResolvedPlaybackUrl source) : IAsyncDisposable
{
    internal const int MaxRange = 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, MaxResponseDrainSize = 0,
        ActivityHeadersPropagator = null,
        // A whole bounded response can arrive without waiting for repeated HTTP/2 window updates on a high-RTT link.
        InitialHttp2StreamWindowSize = MaxRange,
    });
    private int bytesRemaining;
    private Task? finishing;
    private CancellationTokenSource? finishTimeout;
    internal long Length { get; private set; }
    internal ReadOnlyMemory<byte> Header { get; private set; }

    internal void BeginRequest() => Interlocked.Exchange(ref bytesRemaining, 24 * 1024 * 1024);

    internal async Task ReadHeaderAsync(CancellationToken token)
    {
        using var response = await OpenAsync(0, 64 * 1024, token).ConfigureAwait(false);
        var bytes = GC.AllocateUninitializedArray<byte>(Size(response));
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await body.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        Header = bytes;
    }

    internal static int Size(HttpResponseMessage response)
    {
        var range = response.Content.Headers.ContentRange!;
        return (int)(range.To!.Value - range.From!.Value + 1);
    }

    // 服务端可能对 206 主动截短。后续沿用已知上限，避免按未实际交付的长度耗尽读取预算。
    internal async Task ReadExactlyAsync(long offset, Memory<byte> remaining, int limit, CancellationToken token)
    {
        while (!remaining.IsEmpty)
        {
            using var part = await OpenAsync(offset, Math.Min(limit, remaining.Length), token).ConfigureAwait(false);
            int count = Size(part);
            await using var stream = await part.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(remaining[..count], token).ConfigureAwait(false);
            offset += count;
            remaining = remaining[count..];
            // 极短响应也必须消耗足够的请求预算，不能让一次定位产生几千次往返。
            limit = Math.Max(count, 64 * 1024);
        }
    }

    internal async Task<HttpResponseMessage> OpenAsync(long start, int size, CancellationToken token)
    {
        // A previous keyframe can already be on screen while its bounded response is completing.
        if (finishing is not null)
        {
            await finishing.WaitAsync(token).ConfigureAwait(false);
            finishing = null;
        }
        if (Length > 0) size = (int)Math.Min(size, Length - start);
        if (size is <= 0 or > MaxRange || Interlocked.Add(ref bytesRemaining, -size) < 0)
            throw new InvalidDataException("预览读取超出范围。");
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Address)
        {
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        foreach (var (key, value) in source.Headers)
        {
            if (!key.Equals("Range", StringComparison.OrdinalIgnoreCase) && !key.Equals("Host", StringComparison.OrdinalIgnoreCase) &&
                !value.AsSpan().ContainsAny('\r', '\n', '\0')) request.Headers.TryAddWithoutValidation(key, value);
        }
        var end = start + (size - 1);
        request.Headers.Range = new RangeHeaderValue(start, end);
        var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" || range.From != start ||
            range.To is not long to || to > end || to < start || range.Length is not long total || total <= to ||
            (Length != 0 && Length != total) || response.Content.Headers.ContentEncoding.Count != 0 ||
            response.Content.Headers.ContentLength is long declared && declared != to - start + 1)
        {
            response.Dispose();
            throw new InvalidDataException("片源未提供有效的预览范围。");
        }
        Length = total;
        return response;
    }

    // Aborting a partially consumed HTTP/2 stream can make the next seek pay another connection
    // setup. Finish only the already validated range; never drain an ignored Range or a redirect.
    // The next OpenAsync waits before reusing the packet buffer. The current frame does not wait.
    internal void FinishRange(HttpResponseMessage response, Stream body, Memory<byte> tail)
    {
        finishTimeout ??= new CancellationTokenSource();
        if (!finishTimeout.TryReset())
        {
            finishTimeout.Dispose();
            finishTimeout = new CancellationTokenSource();
        }
        finishTimeout.CancelAfter(TimeSpan.FromMilliseconds(750));
        finishing = FinishAsync(response, body, tail, finishTimeout.Token);
    }

    private static async Task FinishAsync(HttpResponseMessage response, Stream body, Memory<byte> tail, CancellationToken token)
    {
        using (response)
        {
            try { await body.ReadExactlyAsync(tail, token).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
            {
                // Only unused trailing bytes were lost. The full, verified picture was read before this started.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (finishing is not null)
        {
            finishTimeout!.Cancel();
            await finishing.ConfigureAwait(false);
        }
        finishTimeout?.Dispose();
        finishTimeout = null;
        finishing = null;
    }
}
