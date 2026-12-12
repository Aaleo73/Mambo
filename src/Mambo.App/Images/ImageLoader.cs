using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Mambo.App.Platform;
using Mambo.Core.Contracts;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Mambo.App.Images;

/// <summary>
/// 从 IImageService 取压缩字节，按显示尺寸 × XamlRoot 缩放率的物理像素解码成 BitmapImage；
/// 同图同尺寸合并并发请求并限制同时解码数，避免快速滚动时突发解码冲垮渲染帧率。只在 UI 线程使用。
/// </summary>
public sealed class ImageLoader : IDisposable, IAsyncDisposable
{
    private const int MaxConcurrentDecodes = 6;
    private const int CardStartsPerFrame = 4;
    private readonly Queue<(RemoteImage Target, int Version)> pendingCards = [];
    private readonly IImageService images;
    private readonly DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
    private readonly DecodedImageCache<BitmapImage> decoded = new();
    private readonly SemaphoreSlim decodeSlots = new(MaxConcurrentDecodes, MaxConcurrentDecodes);
    private readonly Dictionary<(ImageRef Image, int Width), InFlightDecode> inFlight = [];
    private long fetchStartedCount;
    private long decodedHitCount;
    private int activeFetchCount;
    private bool disposed;

    public ImageLoader(IImageService images)
    {
        this.images = images;
    }

    /// <summary>XAML 中直接声明的 RemoteImage 无法注入服务，经此取得。</summary>
    public static ImageLoader? Current { get; internal set; }

    internal long FetchStartedCount => Interlocked.Read(ref fetchStartedCount);
    internal long DecodedHitCount => Interlocked.Read(ref decodedHitCount);
    internal int ActiveFetchCount => Volatile.Read(ref activeFetchCount);
    internal bool HasPendingDecodes => pendingCards.Count != 0 || inFlight.Count != 0;

    // 虚拟化布局可能在同一次测量中反复借用同一个容器。只为最后一次绑定取图，
    // 把冷图启动成本分摊到后续帧；已解码命中、Hero 和时间轴预览不排队。
    internal void QueueCard(RemoteImage target, int version)
    {
        if (pendingCards.Count == 0) CompositionTarget.Rendering += StartCards;
        pendingCards.Enqueue((target, version));
    }

    private void StartCards(object? sender, object args)
    {
        var budget = CardStartBudget(pendingCards.Count, inFlight.Count,
            pendingCards.TryPeek(out var head) && head.Target.IsAdaptivePoster);
        while (budget > 0 && pendingCards.TryDequeue(out var card))
            if (card.Target.StartQueuedLoad(this, card.Version)) budget--;
        if (pendingCards.Count == 0) CompositionTarget.Rendering -= StartCards;
    }

    // 网格首次实现时有多排冷图同时入队，先填满现有解码槽。普通滚动、在途积压和其他卡片保持原预算。
    internal static int CardStartBudget(int pending, int active, bool adaptivePoster) =>
        adaptivePoster && pending >= 2 * MaxConcurrentDecodes && active <= MaxConcurrentDecodes
            ? MaxConcurrentDecodes : CardStartsPerFrame;

    private void ClearPendingCards()
    {
        if (pendingCards.Count == 0) return;
        CompositionTarget.Rendering -= StartCards;
        while (pendingCards.TryDequeue(out var card)) card.Target.CancelQueuedLoad(card.Version);
    }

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
        ClearPendingCards();
        decoded.Clear();
        inFlight.Clear();
    }

    public ValueTask DisposeAsync() => queue.DisposeOnUiThreadAsync(this);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ClearPendingCards();
        decoded.Dispose();
        inFlight.Clear();
        decodeSlots.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
    }

    public Task<BitmapImage?> LoadAsync(ImageRef image, double dipWidth, double scale, ImagePriority priority, CancellationToken cancellationToken) =>
        LoadPixelsAsync(image, GetPixelWidth(dipWidth, scale), priority, cancellationToken);

    internal async Task<BitmapImage?> LoadPixelsAsync(ImageRef image, int pixelWidth, ImagePriority priority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        var generation = decoded.Generation;
        var cacheToken = decoded.Token;
        cancellationToken.ThrowIfCancellationRequested();
        cacheToken.ThrowIfCancellationRequested();
        if (pixelWidth <= 0) return null;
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
            // 共享解码已绑定缓存代际。清缓存时旧图失效，只有调用方自己的取消才中断等待。
            var bitmap = await flight.Task.WaitAsync(cancellationToken);
            return cacheToken.IsCancellationRequested ? null : bitmap;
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
            var bytes = await FetchBytesAsync(image, pixelWidth, priority, token);
            // 取图完成到 UI 续体之间可能已经关窗。已释放的信号量会先于取消令牌抛错。
            if (bytes.IsEmpty || token.IsCancellationRequested) return null;
            await decodeSlots.WaitAsync(token);
            acquiredSlot = true;
            // 流的创建和写入也算在解码并发内；WinRT 流和位图始终在同一 UI 套间创建。
            using var stream = await CreateStreamAsync(bytes, token);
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
            if (acquiredSlot && !disposed) decodeSlots.Release();
            if (inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                inFlight.Remove(key);
            flight.Dispose();
        }
    }

    internal static int GetPixelWidth(double dipWidth, double scale, bool adaptivePoster = false)
    {
        if (!double.IsFinite(dipWidth) || dipWidth <= 0 || !double.IsFinite(scale) || scale <= 0) return 0;
        // 只对自适应海报在 DPI 换算后向上对齐，最多多解码 7 个物理像素，避免相邻列宽各占一份位图。
        var pixels = dipWidth * scale;
        return (int)Math.Min(int.MaxValue, adaptivePoster ? Math.Ceiling(pixels / 8) * 8 : Math.Ceiling(pixels));
    }

    /// <summary>取图失败（缺图、网络）返回 null，占位保持不变；主动取消照常抛出。</summary>
    public async Task<IRandomAccessStream?> FetchStreamAsync(ImageRef image, int pixelWidth, ImagePriority priority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        var cacheToken = decoded.Token;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cacheToken);
        try
        {
            var bytes = await FetchBytesAsync(image, pixelWidth, priority, scope.Token);
            return bytes.IsEmpty ? null : await CreateStreamAsync(bytes, scope.Token);
        }
        catch (OperationCanceledException) when (cacheToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<ReadOnlyMemory<byte>> FetchBytesAsync(ImageRef image, int pixelWidth, ImagePriority priority, CancellationToken token)
    {
        Interlocked.Increment(ref fetchStartedCount);
        Interlocked.Increment(ref activeFetchCount);
        try
        {
            return await images.FetchAsync(image, Math.Max(1, pixelWidth), priority, token).ConfigureAwait(false);
        }
        catch (AppException)
        {
            return default;
        }
        finally { Interlocked.Decrement(ref activeFetchCount); }
    }

    private static async Task<IRandomAccessStream> CreateStreamAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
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
