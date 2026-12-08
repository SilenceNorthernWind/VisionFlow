using System.Collections.Concurrent;

namespace VisionFlow.Core.Diagnostics;

/// <summary>
/// 以 <see cref="WeakReference{T}"/> 保存值的缓存：不使用时可被 GC 回收，
/// 同时用容量上限与定期清理避免键本身无限增长（例如模型文件反复替换）。
/// 适合大对象缓存（ONNX 模型、模板、解码结果），不改变调用方的生命周期语义。
/// </summary>
public sealed class WeakReferenceCache<TKey, TValue>
    where TKey : notnull
    where TValue : class
{
    private readonly ConcurrentDictionary<TKey, WeakReference<TValue>> _entries = new();
    private readonly int _maxEntries;
    private int _operations;

    public WeakReferenceCache(int maxEntries = 64)
    {
        _maxEntries = Math.Max(4, maxEntries);
    }

    public int Count => _entries.Count;

    /// <summary>取缓存中的值；已被回收或不存在时调用工厂重建。</summary>
    public TValue GetOrAdd(TKey key, Func<TKey, TValue> factory)
    {
        if (_entries.TryGetValue(key, out var reference) && reference.TryGetTarget(out var cached))
        {
            return cached;
        }

        var value = factory(key);
        _entries[key] = new WeakReference<TValue>(value);

        if (Interlocked.Increment(ref _operations) % 32 == 0 || _entries.Count > _maxEntries)
        {
            Prune();
        }

        return value;
    }

    public bool TryGet(TKey key, out TValue? value)
    {
        if (_entries.TryGetValue(key, out var reference) && reference.TryGetTarget(out var cached))
        {
            value = cached;
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>清理已被回收的槽位；返回清理数量。</summary>
    public int Prune()
    {
        var removed = 0;
        foreach (var pair in _entries)
        {
            if (!pair.Value.TryGetTarget(out _) && _entries.TryRemove(pair.Key, out _))
            {
                removed++;
            }
        }

        return removed;
    }

    public void Clear() => _entries.Clear();
}
