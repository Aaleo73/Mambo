using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mambo.Core.Contracts;
using Mambo.Core.Persistence;

namespace Mambo.Core.Images;

public sealed record ImageRequestKey(string Server, string ItemId, ImageKind Type, string? Tag,
    int MaxWidth, int MaxHeight = 0, int Index = 0, int Quality = 90)
{
    public long? PositionTicks { get; init; }
    public string? MediaSourceId { get; init; }

    public string Hash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Type == ImageKind.Thumbnail
        ? string.Create(CultureInfo.InvariantCulture, $"frame:{Server.Length}:{Server}:{ItemId.Length}:{ItemId}:{Tag?.Length}:{Tag}:{MaxWidth}:{MaxHeight}:{Quality}:{PositionTicks}:{MediaSourceId?.Length}:{MediaSourceId}")
        : string.Create(CultureInfo.InvariantCulture, $"{Server}|{ItemId}|{Type}|{Tag}|{MaxWidth}|{MaxHeight}|{Index}|{Quality}")))).ToLowerInvariant();
    public override string ToString() => $"ImageRequestKey {{ {Hash} }}";
}

public sealed record ImageCacheLimits(long MemoryBytes = 64 * 1024 * 1024, int MaxEntryBytes = 16 * 1024 * 1024,
    long DiskBytes = 512 * 1024 * 1024, long DiskCheckBytes = 32 * 1024 * 1024);

/// <summary>Compressed-byte LRU and a versioned, tag-only disk cache with concurrent disk I/O.</summary>
public sealed class ImageByteCache : IDisposable, IAsyncDisposable
{
    private static ReadOnlySpan<byte> Magic => "MAMBOIMG"u8;
    private const int HeaderSize = 16;
    private const int MaxConcurrentIo = 8;
    private static readonly TimeSpan AccessTimeTouchInterval = TimeSpan.FromMinutes(15);
    private readonly string directory;
    private readonly TimeProvider clock;
    private readonly ImageCacheLimits limits;
    private readonly object gate = new();
    private readonly SemaphoreSlim exclusiveGate = new(1, 1);
    private readonly SemaphoreSlim ioSlots = new(MaxConcurrentIo, MaxConcurrentIo);
    private readonly Dictionary<string, LinkedListNode<MemoryEntry>> memory = new(StringComparer.Ordinal);
    private readonly LinkedList<MemoryEntry> lru = new();
    private readonly Queue<PendingWrite> pending = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly Func<string, ReadOnlyMemory<byte>, CancellationToken, Task> writeFile;
    private readonly int maxPendingEntries;
    private readonly long maxPendingBytes;
    private Task? writer;
    private CancellationTokenSource? activeWrite;
    private int clearsInProgress;
    private int pendingEntries;
    private long pendingBytes;
    private long memoryBytes;
    private long writtenSinceCheck;
    private int generation;
    private bool disposed;
    private Task? cleanupTask;

    public ImageByteCache(AppPaths paths, TimeProvider? timeProvider = null, ImageCacheLimits? limits = null)
        : this(paths, timeProvider, limits,
            static (path, data, token) => AtomicFile.WriteAsync(path, data, cancellationToken: token)) { }

    internal ImageByteCache(AppPaths paths, TimeProvider? timeProvider, ImageCacheLimits? limits,
        Func<string, ReadOnlyMemory<byte>, CancellationToken, Task> writeFile,
        int maxPendingEntries = 32, long maxPendingBytes = 32 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(paths);
        directory = paths.Images;
        clock = timeProvider ?? TimeProvider.System;
        this.limits = limits ?? new();
        this.writeFile = writeFile;
        this.maxPendingEntries = maxPendingEntries;
        this.maxPendingBytes = maxPendingBytes;
        if (this.limits.MemoryBytes < 0 || this.limits.DiskBytes < 0 || this.limits.MaxEntryBytes <= 0 || this.limits.DiskCheckBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits));
    }

    public int Generation => Volatile.Read(ref generation);
    public int MaxEntryBytes => limits.MaxEntryBytes;
    public long MemoryBytes { get { lock (gate) return memoryBytes; } }

    public async Task<ReadOnlyMemory<byte>?> TryGetAsync(ImageRequestKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        var hash = key.Hash;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (clearsInProgress != 0) return null;
            if (FindMemory(hash) is { } cached) return cached;
        }
        if (string.IsNullOrEmpty(key.Tag)) return null;
        await ioSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 空闲的信号量会同步完成；File.Exists、Open 和 Length 仍可能阻塞滚动布局。
            if (SynchronizationContext.Current is not null)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            cancellationToken.ThrowIfCancellationRequested();
            var path = PathFor(hash);
            if (!File.Exists(path)) return null;
            byte[] data;
            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous))
            {
                if (file.Length < HeaderSize || file.Length > (long)limits.MaxEntryBytes + HeaderSize) return null;
                data = new byte[(int)file.Length];
                await file.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            }
            if (data.Length < HeaderSize || data.Length > limits.MaxEntryBytes + HeaderSize ||
                !data.AsSpan(0, 8).SequenceEqual(Magic) || BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8)) != 1 ||
                BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12)) != data.Length - HeaderSize)
            {
                try { File.Delete(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return null;
            }
            var bytes = data.AsMemory(HeaderSize);
            var now = clock.GetUtcNow().UtcDateTime;
            var lastWrite = File.GetLastWriteTimeUtc(path);
            if (now - lastWrite >= AccessTimeTouchInterval || lastWrite - now >= AccessTimeTouchInterval)
                File.SetLastWriteTimeUtc(path, now);
            lock (gate) Remember(hash, bytes);
            return bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        finally { ioSlots.Release(); }
    }

    internal ReadOnlyMemory<byte>? TryGetPublished(string hash, int version)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return clearsInProgress == 0 && version == generation ? FindMemory(hash) : null;
        }
    }

    private ReadOnlyMemory<byte>? FindMemory(string hash)
    {
        if (!memory.TryGetValue(hash, out var node)) return null;
        lru.Remove(node);
        lru.AddFirst(node);
        return node.Value.Bytes;
    }

    public async Task StoreAsync(ImageRequestKey key, ReadOnlyMemory<byte> bytes,
        int? expectedGeneration = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        var hash = key.Hash;
        int version;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            version = expectedGeneration ?? generation;
            if (clearsInProgress != 0 || version != generation || bytes.IsEmpty || bytes.Length > limits.MaxEntryBytes) return;
            Remember(hash, bytes.ToArray());
        }
        if (!string.IsNullOrEmpty(key.Tag) && limits.DiskBytes > 0)
            await PersistAsync(hash, bytes, version, cancellationToken).ConfigureAwait(false);
    }

    // DownloadBytesAsync owns this array. The memory LRU and disk queue share it without copying.
    internal void PublishDownloaded(ImageRequestKey key, byte[] bytes, int version, CancellationToken accountToken)
    {
        var hash = key.Hash;
        lock (gate)
        {
            if (disposed || clearsInProgress != 0 || version != generation || accountToken.IsCancellationRequested) return;
            Remember(hash, bytes);
            if (string.IsNullOrEmpty(key.Tag) || limits.DiskBytes == 0 ||
                pendingEntries >= maxPendingEntries || bytes.Length > maxPendingBytes - pendingBytes) return;
            pending.Enqueue(new(hash, bytes, version, accountToken));
            pendingEntries++;
            pendingBytes += bytes.Length;
            writer ??= Task.Run(ProcessPendingAsync, CancellationToken.None);
        }
    }

    internal Task WaitForPendingWritesAsync()
    {
        lock (gate) return writer ?? Task.CompletedTask;
    }

    private async Task ProcessPendingAsync()
    {
        while (true)
        {
            PendingWrite item;
            CancellationTokenSource lifetime;
            lock (gate)
            {
                if (!pending.TryDequeue(out item!))
                {
                    writer = null;
                    return;
                }
                lifetime = CancellationTokenSource.CreateLinkedTokenSource(item.AccountToken, shutdown.Token);
                activeWrite = lifetime;
            }
            try
            {
                await PersistAsync(item.Hash, item.Bytes, item.Generation, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            // Persistence is best effort. A failure in one file must not stop subsequent writes.
            catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException)) { }
            finally
            {
                lock (gate)
                {
                    activeWrite = null;
                    pendingEntries--;
                    pendingBytes -= item.Bytes.Length;
                }
                lifetime.Dispose();
            }
        }
    }

    private async Task PersistAsync(string hash, ReadOnlyMemory<byte> bytes, int version, CancellationToken cancellationToken)
    {
        await exclusiveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (version != Generation) return;
            var data = new byte[HeaderSize + bytes.Length];
            Magic.CopyTo(data);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), 1);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), bytes.Length);
            bytes.CopyTo(data.AsMemory(HeaderSize));
            var path = PathFor(hash);
            await writeFile(path, data, cancellationToken).ConfigureAwait(false);
            File.SetLastWriteTimeUtc(path, clock.GetUtcNow().UtcDateTime);
            writtenSinceCheck += data.Length;
            if (writtenSinceCheck >= limits.DiskCheckBytes)
            {
                writtenSinceCheck = 0;
                TrimDisk(cancellationToken);
            }
        }
        catch (AppException error) when (error.Error.Kind == AppErrorKind.Persistence) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally { exclusiveGate.Release(); }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task writeCanceled;
        Task barrier;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            clearsInProgress++;
            DiscardPending();
            writeCanceled = activeWrite?.CancelAsync() ?? Task.CompletedTask;
            barrier = AcquireExclusiveAsync(cancellationToken);
        }
        var acquired = false;
        try
        {
            await barrier.ConfigureAwait(false);
            acquired = true;
            await writeCanceled.ConfigureAwait(false);
            lock (gate)
            {
                Interlocked.Increment(ref generation);
                memory.Clear();
                lru.Clear();
                memoryBytes = 0;
            }
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.img", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Delete(file);
                }
            }
            writtenSinceCheck = 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new AppException(new(AppErrorKind.Persistence, ErrorCodes.PersistenceFailed, "无法清除图片缓存，请检查磁盘权限。", true)); }
        finally
        {
            if (acquired) ReleaseExclusive();
            lock (gate) clearsInProgress--;
        }
    }

    private async Task AcquireExclusiveAsync(CancellationToken cancellationToken = default)
    {
        await exclusiveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var acquired = 0;
        try
        {
            for (; acquired < MaxConcurrentIo; acquired++)
                await ioSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (acquired > 0) ioSlots.Release(acquired);
            exclusiveGate.Release();
            throw;
        }
    }

    private void ReleaseExclusive()
    {
        ioSlots.Release(MaxConcurrentIo);
        exclusiveGate.Release();
    }

    private void DiscardPending()
    {
        while (pending.TryDequeue(out var item))
        {
            pendingEntries--;
            pendingBytes -= item.Bytes.Length;
        }
    }

    // Called with gate held.
    private void Remember(string hash, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > limits.MemoryBytes) return;
        if (memory.Remove(hash, out var previous)) { lru.Remove(previous); memoryBytes -= previous.Value.Bytes.Length; }
        var node = lru.AddFirst(new MemoryEntry(hash, bytes));
        memory.Add(hash, node);
        memoryBytes += bytes.Length;
        while (memoryBytes > limits.MemoryBytes && lru.Last is { } last)
        {
            memory.Remove(last.Value.Hash);
            lru.RemoveLast();
            memoryBytes -= last.Value.Bytes.Length;
        }
    }

    private string PathFor(string hash) => Path.Combine(directory, hash[..2], hash + ".img");

    private void TrimDisk(CancellationToken token)
    {
        if (!Directory.Exists(directory)) return;
        var files = Directory.EnumerateFiles(directory, "*.img", SearchOption.AllDirectories).Select(path => new FileInfo(path))
            .OrderBy(file => file.LastWriteTimeUtc).ThenBy(file => file.FullName, StringComparer.Ordinal).ToArray();
        var total = files.Sum(file => file.Length);
        if (total <= limits.DiskBytes) return;
        var target = (long)(limits.DiskBytes * 0.9);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var length = file.Length;
            file.Delete();
            total -= length;
            if (total <= target) break;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            DiscardPending();
            shutdown.Cancel();
            cleanupTask = CleanupAsync();
        }
    }

    private async Task CleanupAsync()
    {
        try
        {
            if (writer is not null) await writer.ConfigureAwait(false);
        }
        finally
        {
            await AcquireExclusiveAsync().ConfigureAwait(false);
            ReleaseExclusive();
            ioSlots.Dispose();
            exclusiveGate.Dispose();
            shutdown.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        Task cleanup;
        lock (gate) cleanup = cleanupTask!;
        await cleanup.ConfigureAwait(false);
    }
    private sealed record MemoryEntry(string Hash, ReadOnlyMemory<byte> Bytes);
    private sealed record PendingWrite(string Hash, byte[] Bytes, int Generation, CancellationToken AccountToken);
}
