using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Mambo.Core.Contracts;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Mambo.App.Images;

/// <summary>
/// 从 IImageService 取压缩字节，按显示尺寸 × XamlRoot 缩放率的物理像素解码成 BitmapImage；
/// 同图同尺寸合并并发请求并限制同时解码数，避免快速滚动时突发解码冲垮渲染帧率。只在 UI 线程使用。
/// </summary>
public sealed class ImageLoader : IDisposable
{
    private const int MaxConcurrentDecodes = 6;
    private readonly IImageService images;
    private readonly DecodedImageCache<BitmapImage> decoded = new();
    private readonly SemaphoreSlim decodeSlots = new(MaxConcurrentDecodes, MaxConcurrentDecodes);
    private readonly Dictionary<(ImageRef Image, int Width), InFlightDecode> inFlight = [];
    private long fetchStartedCount;
    private long decodedHitCount;
    private int activeFetchCount;

    public ImageLoader(IImageService images)
    {
        this.images = images;
        Current = this;
    }

    /// <summary>XAML 中直接声明的 RemoteImage 无法注入服务，经此取得。</summary>
    public static ImageLoader? Current { get; internal set; }

    internal long FetchStartedCount => Interlocked.Read(ref fetchStartedCount);
    internal long DecodedHitCount => Interlocked.Read(ref decodedHitCount);
    internal int ActiveFetchCount => Volatile.Read(ref activeFetchCount);
    internal bool HasPendingDecodes => inFlight.Count != 0;

    /// <summary>缓存键使用物理像素宽度，避免不同 DPI 下复用低分辨率位图。</summary>
    public BitmapImage? TryGetDecoded(ImageRef image, int pixelWidth)
    {
        var value = decoded.Get(image, pixelWidth);
        if (value is not null) Interlocked.Increment(ref decodedHitCount);
        return value;
    }

    /// <summary>账号变化时在清理旧页面前调用；清缓存也可调用。</summary>
    public void ClearDecodedCache()
    {
        decoded.Clear();
        foreach (var entry in inFlight.Values.ToArray()) entry.Cancel();
        inFlight.Clear();
    }

    public void Dispose()
    {
        foreach (var entry in inFlight.Values.ToArray()) entry.Cancel();
        inFlight.Clear();
        decoded.Dispose();
        decodeSlots.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
    }

    public async Task<BitmapImage?> LoadAsync(ImageRef image, double dipWidth, double scale, ImagePriority priority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        var generation = decoded.Generation;
        var cacheToken = decoded.Token;
        cancellationToken.ThrowIfCancellationRequested();
        cacheToken.ThrowIfCancellationRequested();
        var pixelWidth = GetPixelWidth(dipWidth, scale);
        if (pixelWidth == 0) return null;
        if (TryGetDecoded(image, pixelWidth) is { } hit) return hit;

        var key = (image, pixelWidth);
        if (!inFlight.TryGetValue(key, out var flight))
        {
            flight = new InFlightDecode(cacheToken);
            inFlight[key] = flight;
            flight.Task = DecodeCoreAsync(key, image, pixelWidth, priority, generation, flight);
        }
        flight.Waiters++;
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cacheToken);
            return await flight.Task.WaitAsync(wait.Token);
        }
        finally
        {
            flight.Waiters--;
            if (flight.Waiters <= 0 && !flight.Task.IsCompleted)
            {
                flight.Cancel();
                if (inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                    inFlight.Remove(key);
            }
        }
    }

    private async Task<BitmapImage?> DecodeCoreAsync((ImageRef Image, int Width) key, ImageRef image, int pixelWidth,
        ImagePriority priority, int generation, InFlightDecode flight)
    {
        var token = flight.Token;
        var acquiredSlot = false;
        try
        {
            using var stream = await FetchStreamAsync(image, pixelWidth, priority, token);
            if (stream is null) return null;
            token.ThrowIfCancellationRequested();
            await decodeSlots.WaitAsync(token);
            acquiredSlot = true;
            token.ThrowIfCancellationRequested();
            // 位图从流创建时尚未挂到 XamlRoot；显式使用物理像素，不依赖隐式的 DPI 推断。
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Physical, DecodePixelWidth = pixelWidth };
            try { await bitmap.SetSourceAsync(stream); }
            catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
            token.ThrowIfCancellationRequested();
            if (!decoded.Set(image, pixelWidth, bitmap, generation)) return null;
            return bitmap;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (acquiredSlot) decodeSlots.Release();
            if (inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                inFlight.Remove(key);
            flight.Dispose();
        }
    }

    internal static int GetPixelWidth(double dipWidth, double scale) =>
        double.IsFinite(dipWidth) && dipWidth > 0 && double.IsFinite(scale) && scale > 0
            ? (int)Math.Min(int.MaxValue, Math.Ceiling(dipWidth * scale)) : 0;

    /// <summary>取图失败（缺图、网络）返回 null，占位保持不变；主动取消照常抛出。</summary>
    public async Task<IRandomAccessStream?> FetchStreamAsync(ImageRef image, int pixelWidth, ImagePriority priority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, decoded.Token);
        var token = scope.Token;
        ReadOnlyMemory<byte> bytes;
        Interlocked.Increment(ref fetchStartedCount);
        Interlocked.Increment(ref activeFetchCount);
        try
        {
            bytes = await images.FetchAsync(image, Math.Max(1, pixelWidth), priority, token);
        }
        catch (AppException)
        {
            return null;
        }
        finally { Interlocked.Decrement(ref activeFetchCount); }
        var buffer = MemoryMarshal.TryGetArray(bytes, out var segment) && segment.Array is not null
            ? segment.Array.AsBuffer(segment.Offset, segment.Count)
            : bytes.ToArray().AsBuffer();
        var stream = new InMemoryRandomAccessStream();
        try
        {
            await stream.WriteAsync(buffer).AsTask(token);
            token.ThrowIfCancellationRequested();
            stream.Seek(0);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private sealed class InFlightDecode(CancellationToken cacheToken) : IDisposable
    {
        private readonly CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(cacheToken);
        private bool disposed;
        public CancellationToken Token => cancellation.Token;
        public int Waiters { get; set; }
        public Task<BitmapImage?> Task { get; set; } = System.Threading.Tasks.Task.FromResult<BitmapImage?>(null);

        public void Cancel()
        {
            if (disposed) return;
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            cancellation.Dispose();
        }
    }
}
