using System.Collections.Concurrent;
using VisionFlow.Core.Runtime;
using ZiggyCreatures.Caching.Fusion;

namespace VisionFlow.Engine.Caching;

/// <summary>
/// 基于 FusionCache 的中间运行图缓存。
/// 以 runId + 节点 ID 为键保存各端口输出，默认保留 4 小时，
/// 供下游取数、运行监控回看以及检查点落盘复用。
/// </summary>
public sealed class FusionIntermediateResultCache : IIntermediateResultCache
{
    private static readonly IReadOnlyDictionary<string, object?> Empty =
        new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan EntryDuration = TimeSpan.FromHours(4);

    private readonly FusionCache _cache;
    private readonly ConcurrentDictionary<string, byte> _keys = new(StringComparer.Ordinal);

    public FusionIntermediateResultCache()
    {
        _cache = new FusionCache(new FusionCacheOptions());
    }

    public void Set(string runId, string nodeId, IReadOnlyDictionary<string, object?> outputs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentNullException.ThrowIfNull(outputs);

        var key = Key(runId, nodeId);
        var snapshot = new Dictionary<string, object?>(outputs, StringComparer.OrdinalIgnoreCase);
        _cache.Set(key, snapshot, EntryDuration);
        _keys[key] = 0;
    }

    public bool TryGet(string runId, string nodeId, out IReadOnlyDictionary<string, object?> outputs)
    {
        var key = Key(runId, nodeId);
        var value = _cache.GetOrDefault<Dictionary<string, object?>>(key);
        if (value is not null)
        {
            outputs = value;
            return true;
        }

        _keys.TryRemove(key, out _);
        outputs = Empty;
        return false;
    }

    public void RemoveRun(string runId)
    {
        var prefix = runId + "|";
        foreach (var key in _keys.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;

            _cache.Remove(key);
            _keys.TryRemove(key, out _);
        }
    }

    private static string Key(string runId, string nodeId) => runId + "|" + nodeId;
}
