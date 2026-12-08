using System.Collections.Concurrent;

namespace VisionFlow.Core.Runtime;

/// <summary>
/// 中间运行图缓存：以“运行 ID + 节点 ID”为键保存节点各端口的输出值，
/// 供下游节点取数、检查点落盘和断点续跑使用。
/// Core 只依赖该抽象，运行宿主可替换为 FusionCache 等实现。
/// </summary>
public interface IIntermediateResultCache
{
    void Set(string runId, string nodeId, IReadOnlyDictionary<string, object?> outputs);

    bool TryGet(string runId, string nodeId, out IReadOnlyDictionary<string, object?> outputs);

    void RemoveRun(string runId);
}

/// <summary>默认的进程内缓存实现，用于测试或未注册外部缓存时的回退。</summary>
public sealed class InMemoryIntermediateResultCache : IIntermediateResultCache
{
    private readonly ConcurrentDictionary<string, Dictionary<string, object?>> _items = new(StringComparer.Ordinal);

    public void Set(string runId, string nodeId, IReadOnlyDictionary<string, object?> outputs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentNullException.ThrowIfNull(outputs);

        _items[Key(runId, nodeId)] = new Dictionary<string, object?>(outputs, StringComparer.OrdinalIgnoreCase);
    }

    public bool TryGet(string runId, string nodeId, out IReadOnlyDictionary<string, object?> outputs)
    {
        if (_items.TryGetValue(Key(runId, nodeId), out var bag))
        {
            outputs = bag;
            return true;
        }

        outputs = Empty;
        return false;
    }

    public void RemoveRun(string runId)
    {
        var prefix = runId + "|";
        foreach (var key in _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _items.TryRemove(key, out _);
        }
    }

    private static readonly IReadOnlyDictionary<string, object?> Empty =
        new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    private static string Key(string runId, string nodeId) => runId + "|" + nodeId;
}
