namespace VisionFlow.Sdk;

/// <summary>单个节点的运行结果。</summary>
public sealed class VisionNodeRunInfo
{
    public string NodeId { get; init; } = string.Empty;

    public string NodeName { get; init; } = string.Empty;

    public string TypeKey { get; init; } = string.Empty;

    public VisionNodeState State { get; init; }

    public double DurationMs { get; init; }

    public string? Error { get; init; }

    public IReadOnlyDictionary<string, double> Metrics { get; init; } = EmptyMetrics.Value;

    /// <summary>该节点输出的全部结构化数据，按端口名查找。</summary>
    public IReadOnlyList<VisionData> Data { get; init; } = Array.Empty<VisionData>();

    /// <summary>该节点的统一结构化结果；节点没有 Result 端口时为 null。</summary>
    public VisionResult? Result { get; init; }

    /// <summary>状态的中文说明。</summary>
    public string StateText => State switch
    {
        VisionNodeState.Waiting => "等待",
        VisionNodeState.Running => "运行中",
        VisionNodeState.Succeeded => "成功",
        VisionNodeState.Failed => "失败",
        VisionNodeState.Skipped => "跳过",
        VisionNodeState.Paused => "断点",
        VisionNodeState.Cancelled => "取消",
        _ => "就绪"
    };

    public bool Succeeded => State == VisionNodeState.Succeeded;

    public VisionData? GetData(string portName)
    {
        foreach (var item in Data)
        {
            if (string.Equals(item.PortName, portName, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>按数据类型取第一个输出。</summary>
    public T? Find<T>() where T : VisionData
    {
        foreach (var item in Data)
        {
            if (item is T typed)
            {
                return typed;
            }
        }

        return null;
    }

    public override string ToString() => $"{NodeName} [{TypeKey}] {StateText}";
}

/// <summary>一次工作流运行的完整结果。</summary>
public sealed class VisionRunResult
{
    public string RunId { get; init; } = string.Empty;

    public string WorkflowId { get; init; } = string.Empty;

    public string WorkflowName { get; init; } = string.Empty;

    public VisionRunState State { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset FinishedAt { get; init; }

    public double DurationMs { get; init; }

    public string? Error { get; init; }

    public bool Success => State == VisionRunState.Completed;

    public IReadOnlyList<VisionNodeRunInfo> Nodes { get; init; } = Array.Empty<VisionNodeRunInfo>();

    /// <summary>
    /// 各节点产出的结构化结果数组，按节点执行顺序排列。
    /// 这是 SDK 的主输出：调用方遍历它即可拿到 Pose/Geometry/Measurement 等各类数据。
    /// </summary>
    public IReadOnlyList<VisionResult> VisionResults { get; init; } = Array.Empty<VisionResult>();

    /// <summary>第一个结构化结果，适合只有一个检测目标的场景。</summary>
    public VisionResult? PrimaryVisionResult => VisionResults.FirstOrDefault();

    public int SucceededCount => Nodes.Count(n => n.State == VisionNodeState.Succeeded);

    public int FailedCount => Nodes.Count(n => n.State == VisionNodeState.Failed);

    /// <summary>按节点 Id 或节点名查找节点运行信息（不区分大小写）。</summary>
    public VisionNodeRunInfo? GetNode(string nodeIdOrName)
    {
        foreach (var node in Nodes)
        {
            if (string.Equals(node.NodeId, nodeIdOrName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(node.NodeName, nodeIdOrName, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }
        }

        return null;
    }

    /// <summary>按节点 Id、节点名或类型键查找结构化结果（不区分大小写）。</summary>
    public VisionResult? GetVisionResult(string nodeIdOrName)
    {
        foreach (var node in Nodes)
        {
            if (string.Equals(node.NodeId, nodeIdOrName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(node.NodeName, nodeIdOrName, StringComparison.OrdinalIgnoreCase))
            {
                return node.Result;
            }
        }

        foreach (var result in VisionResults)
        {
            if (string.Equals(result.TypeKey, nodeIdOrName, StringComparison.OrdinalIgnoreCase))
            {
                return result;
            }
        }

        return null;
    }

    /// <summary>按端口名横向收集所有节点的某个结构化输出。</summary>
    public IReadOnlyList<VisionData> GetAllData(string portName)
    {
        var list = new List<VisionData>();
        foreach (var node in Nodes)
        {
            var data = node.GetData(portName);
            if (data is not null)
            {
                list.Add(data);
            }
        }

        return list;
    }

    public override string ToString()
        => $"{WorkflowName} 运行{State} 节点 {Nodes.Count} 结果 {VisionResults.Count}";
}
