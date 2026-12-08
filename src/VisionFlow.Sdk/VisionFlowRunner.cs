using VisionFlow.Algorithms.Nodes;
using VisionFlow.Algorithms.Services;
using VisionFlow.Core.Models;
using VisionFlow.Engine;

namespace VisionFlow.Sdk;

/// <summary>
/// SDK 入口：加载或构造工作流并运行，把结果整理成 <see cref="VisionResult"/> 数组。
/// 一个实例内部持有注册表与引擎，同一时间只允许一个运行，可长期复用。
/// </summary>
public sealed class VisionFlowRunner : IAsyncDisposable
{
    private readonly AlgorithmRegistry _registry;
    private readonly WorkflowEngine _engine;

    public VisionFlowRunner()
    {
        _registry = new AlgorithmRegistry();
        _registry.ScanAssembly(typeof(LoopNode).Assembly);
        _engine = new WorkflowEngine(_registry);
    }

    /// <summary>当前已注册的节点类型清单，用于确认工作流中的 typeKey 是否存在。</summary>
    public IReadOnlyList<VisionNodeTypeInfo> NodeTypes
    {
        get
        {
            var list = new List<VisionNodeTypeInfo>();
            foreach (var descriptor in _registry.Types)
            {
                list.Add(new VisionNodeTypeInfo
                {
                    TypeKey = descriptor.TypeKey,
                    DisplayName = descriptor.DisplayName,
                    Category = descriptor.Category,
                    Description = descriptor.Description,
                    InputPorts = descriptor.Inputs.Select(p => p.Name).ToList(),
                    OutputPorts = descriptor.Outputs.Select(p => p.Name).ToList()
                });
            }

            return list;
        }
    }

    /// <summary>查询某个节点类型的元信息；不存在时返回 null。</summary>
    public VisionNodeTypeInfo? FindNodeType(string typeKey)
    {
        var descriptor = _registry.Find(typeKey);
        return descriptor is null
            ? null
            : new VisionNodeTypeInfo
            {
                TypeKey = descriptor.TypeKey,
                DisplayName = descriptor.DisplayName,
                Category = descriptor.Category,
                Description = descriptor.Description,
                InputPorts = descriptor.Inputs.Select(p => p.Name).ToList(),
                OutputPorts = descriptor.Outputs.Select(p => p.Name).ToList()
            };
    }

    /// <summary>运行整条工作流。</summary>
    public async Task<VisionRunResult> RunAsync(
        VisionWorkflow workflow,
        string? runId = null,
        bool failFast = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return await RunCoreAsync(workflow.Definition, runId, failFast, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>直接按工作流 JSON 运行整条流程。</summary>
    public Task<VisionRunResult> RunJsonAsync(
        string workflowJson,
        string? runId = null,
        bool failFast = true,
        CancellationToken cancellationToken = default)
        => RunAsync(VisionWorkflow.Parse(workflowJson), runId, failFast, cancellationToken);

    /// <summary>直接按 .vflow.json 文件路径运行整条流程。</summary>
    public Task<VisionRunResult> RunFileAsync(
        string workflowFilePath,
        string? runId = null,
        bool failFast = true,
        CancellationToken cancellationToken = default)
        => RunAsync(VisionWorkflow.Load(workflowFilePath), runId, failFast, cancellationToken);

    /// <summary>只运行到指定节点（含其全部上游）。</summary>
    public Task<VisionRunResult> RunToNodeAsync(
        VisionWorkflow workflow,
        string nodeId,
        CancellationToken cancellationToken = default)
        => RunToNodeJsonAsync(workflow.ToJson(false), nodeId, cancellationToken);

    /// <summary>只运行到指定节点，工作流以 JSON 提供。</summary>
    public Task<VisionRunResult> RunToNodeJsonAsync(
        string workflowJson,
        string nodeId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        var workflow = VisionWorkflow.Parse(workflowJson);
        return RunSubsetAsync(workflow.Definition, nodeId, includeUpstream: true, cancellationToken);
    }

    /// <summary>只运行指定节点，可用 <paramref name="seedValues"/> 提供上游已算好的输出。</summary>
    public Task<VisionRunResult> RunOnlyNodeAsync(
        VisionWorkflow workflow,
        string nodeId,
        IReadOnlyDictionary<string, double>? seedValues = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        var seeds = seedValues is null
            ? null
            : new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase)
            {
                [nodeId] = seedValues.ToDictionary(
                    pair => pair.Key,
                    pair => (object?)pair.Value,
                    StringComparer.OrdinalIgnoreCase)
            };

        return RunSubsetAsync(workflow.Definition, nodeId, includeUpstream: false, cancellationToken, seeds);
    }

    /// <summary>一次性运行并释放引擎，适合控制台程序或服务中的单次调用。</summary>
    public static async Task<VisionRunResult> ExecuteAsync(
        string workflowJson,
        CancellationToken cancellationToken = default)
    {
        await using var runner = new VisionFlowRunner();
        return await runner.RunJsonAsync(workflowJson, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<VisionRunResult> RunCoreAsync(
        WorkflowDefinition definition,
        string? runId,
        bool failFast,
        CancellationToken cancellationToken)
    {
        var summary = await _engine.RunAsync(
            definition,
            new RunOptions
            {
                RunId = runId,
                FailFast = failFast,
                PersistCheckpoint = false,
                HonorBreakpoints = false
            },
            cancellationToken).ConfigureAwait(false);

        return ToResult(summary);
    }

    private async Task<VisionRunResult> RunSubsetAsync(
        WorkflowDefinition workflow,
        string nodeId,
        bool includeUpstream,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? seedOutputs = null)
    {
        if (workflow.FindNode(nodeId) is null)
        {
            throw new ArgumentException($"工作流中不存在节点 {nodeId}。", nameof(nodeId));
        }

        var options = new RunOptions
        {
            FailFast = true,
            PersistCheckpoint = false,
            HonorBreakpoints = false,
            IncludeUpstreamNodes = includeUpstream,
            TargetNodeIds = new List<string> { nodeId }
        };

        if (seedOutputs is not null)
        {
            foreach (var pair in seedOutputs)
            {
                options.SeedOutputs[pair.Key] = pair.Value;
                options.PrecompletedNodeIds.Add(pair.Key);
            }
        }

        var summary = await _engine.RunAsync(workflow, options, cancellationToken).ConfigureAwait(false);
        return ToResult(summary);
    }

    private static VisionRunResult ToResult(RunSummary summary)
    {
        var nodes = new List<VisionNodeRunInfo>(summary.Nodes.Count);
        var results = new List<VisionResult>();

        foreach (var node in summary.Nodes)
        {
            var data = new List<VisionData>();
            VisionResult? result = null;

            foreach (var (portName, value) in node.Outputs)
            {
                if (value is VisionResultData visionResultData)
                {
                    result = VisionDataConverter.ConvertVisionResult(visionResultData, node.NodeId, node.NodeName);
                    continue;
                }

                var converted = VisionDataConverter.Convert(value, portName, node.NodeId, node.NodeName);
                if (converted is not null)
                {
                    data.Add(converted);
                }
            }

            if (result is not null)
            {
                result = VisionDataConverter.AttachData(result, data);
            }

            var info = new VisionNodeRunInfo
            {
                NodeId = node.NodeId,
                NodeName = node.NodeName,
                TypeKey = node.TypeKey,
                State = VisionDataConverter.ConvertState(node.Status),
                DurationMs = node.DurationMs,
                Error = node.Error,
                Metrics = EmptyMetrics.Copy(node.Metrics),
                Data = data,
                Result = result
            };

            nodes.Add(info);
            if (info.Result is not null)
            {
                results.Add(info.Result);
            }
        }

        return new VisionRunResult
        {
            RunId = summary.RunId,
            WorkflowId = summary.WorkflowId,
            WorkflowName = summary.WorkflowName,
            State = VisionDataConverter.ConvertState(summary.Status),
            StartedAt = summary.StartedAt,
            FinishedAt = summary.FinishedAt,
            DurationMs = summary.DurationMs,
            Error = summary.Error,
            Nodes = nodes,
            VisionResults = results
        };
    }

    public async ValueTask DisposeAsync()
        => await _engine.DisposeAsync().ConfigureAwait(false);
}
