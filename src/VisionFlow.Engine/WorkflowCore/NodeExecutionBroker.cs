using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using VisionFlow.Core.Models;

namespace VisionFlow.Engine.WorkflowCore;

/// <summary>
/// 引擎与 Workflow Core Step 之间的执行代理。
/// 每个节点执行前注册一个调用，Step 在 Workflow Core 线程中执行并回填 TaskCompletionSource。
/// </summary>
public sealed class NodeExecutionBroker
{
    private readonly ConcurrentDictionary<string, NodeInvocation> _invocations = new(StringComparer.Ordinal);

    public IDisposable Register(
        string runId,
        string nodeId,
        Func<Task<NodeResult>> body,
        out NodeInvocation invocation)
    {
        invocation = new NodeInvocation(body);
        var key = MakeKey(runId, nodeId);
        _invocations[key] = invocation;
        return new Registration(this, key);
    }

    public bool TryGet(string runId, string nodeId, [NotNullWhen(true)] out NodeInvocation? invocation)
        => _invocations.TryGetValue(MakeKey(runId, nodeId), out invocation);

    private void Remove(string key) => _invocations.TryRemove(key, out _);

    private static string MakeKey(string runId, string nodeId) => runId + "|" + nodeId;

    private sealed class Registration : IDisposable
    {
        private readonly NodeExecutionBroker _broker;
        private readonly string _key;
        private int _disposed;

        public Registration(NodeExecutionBroker broker, string key)
        {
            _broker = broker;
            _key = key;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _broker.Remove(_key);
            }
        }
    }
}

public sealed class NodeInvocation
{
    public NodeInvocation(Func<Task<NodeResult>> body)
    {
        Body = body;
    }

    public Func<Task<NodeResult>> Body { get; }

    public TaskCompletionSource<NodeResult> Completion { get; }
        = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
