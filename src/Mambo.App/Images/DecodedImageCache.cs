using Mambo.Core.Contracts;

namespace Mambo.App.Images;

/// <summary>
/// 以物理像素宽度区分的 UI 线程双层 LRU 缓存：
/// 最近使用的条目保持强引用，避免滚出视口一两屏就被 GC 回收导致反复解码；
/// 较旧条目降级为弱引用保留至总上限。换账号或清缓存会取消旧代读取并拒绝旧代回填。
/// </summary>
internal sealed class DecodedImageCache<T>(int capacity = 512, int strongCapacity = 240) : IDisposable where T : class
{
    private readonly int maxCapacity = Math.Max(0, capacity);
    private readonly int maxStrong = Math.Clamp(strongCapacity, 0, Math.Max(0, capacity));
    private readonly Dictionary<(ImageRef Image, int Width), LinkedListNode<Entry>> items = [];
    private readonly LinkedList<Entry> strongLru = new();
    private readonly LinkedList<Entry> weakLru = new();
    private CancellationTokenSource lifetime = new();
    private bool disposed;

    public int Generation { get; private set; }
    public CancellationToken Token => lifetime.Token;
    public int Count => items.Count;

    public T? Get(ImageRef image, int width)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var key = (image, width);
        if (!items.TryGetValue(key, out var node)) return null;
        var entry = node.Value;
        var value = entry.Strong;
        if (value is null && !entry.Weak.TryGetTarget(out value))
        {
            RemoveNode(node);
            return null;
        }
        PromoteToStrong(node, value);
        return value;
    }

    public bool Set(ImageRef image, int width, T value, int generation)
    {
        if (disposed || generation != Generation || maxCapacity <= 0) return false;
        var key = (image, width);
        if (items.TryGetValue(key, out var existing))
        {
            existing.Value.Weak.SetTarget(value);
            PromoteToStrong(existing, value);
            return true;
        }
        var entry = new Entry(key, value, maxStrong > 0);
        var node = new LinkedListNode<Entry>(entry);
        items[key] = node;
        if (maxStrong > 0)
        {
            strongLru.AddFirst(node);
            TrimStrong();
        }
        else
        {
            weakLru.AddFirst(node);
        }
        TrimTotal();
        return true;
    }

    public void Clear()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var previous = lifetime;
        lifetime = new CancellationTokenSource();
        Generation++;
        items.Clear();
        strongLru.Clear();
        weakLru.Clear();
        previous.Cancel();
        previous.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        items.Clear();
        strongLru.Clear();
        weakLru.Clear();
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private void PromoteToStrong(LinkedListNode<Entry> node, T value)
    {
        var entry = node.Value;
        if (maxStrong > 0)
        {
            if (entry.Strong is not null)
            {
                if (!ReferenceEquals(strongLru.First, node))
                {
                    strongLru.Remove(node);
                    strongLru.AddFirst(node);
                }
            }
            else
            {
                weakLru.Remove(node);
                entry.Strong = value;
                strongLru.AddFirst(node);
                TrimStrong();
            }
        }
        else if (!ReferenceEquals(weakLru.First, node))
        {
            weakLru.Remove(node);
            weakLru.AddFirst(node);
        }
    }

    private void TrimStrong()
    {
        while (strongLru.Count > maxStrong && strongLru.Last is { } demoted)
        {
            strongLru.RemoveLast();
            demoted.Value.Strong = null;
            weakLru.AddFirst(demoted);
        }
    }

    private void TrimTotal()
    {
        while (items.Count > maxCapacity)
        {
            if (weakLru.Last is { } oldestWeak)
            {
                RemoveNode(oldestWeak);
            }
            else if (strongLru.Last is { } oldestStrong)
            {
                RemoveNode(oldestStrong);
            }
            else break;
        }
    }

    private void RemoveNode(LinkedListNode<Entry> node)
    {
        var entry = node.Value;
        if (entry.Strong is not null)
        {
            strongLru.Remove(node);
            entry.Strong = null;
        }
        else
        {
            weakLru.Remove(node);
        }
        items.Remove(entry.Key);
    }

    private sealed class Entry((ImageRef Image, int Width) key, T value, bool pinStrong)
    {
        public (ImageRef Image, int Width) Key { get; } = key;
        public WeakReference<T> Weak { get; } = new(value);
        public T? Strong { get; set; } = pinStrong ? value : null;
    }
}
