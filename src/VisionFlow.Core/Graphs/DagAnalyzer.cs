using VisionFlow.Core.Models;

namespace VisionFlow.Core.Graphs;

/// <summary>
/// DAG 解析器：校验图结构，使用 Kahn 算法做拓扑排序，并按最长路径分层。
/// 同一层内的节点相互无依赖，可串行或并行执行；层与层之间严格串行。
/// </summary>
public static class DagAnalyzer
{
    /// <summary>单个工作流的节点数量上限，超过后拒绝执行，避免界面/调度器资源被耗尽。</summary>
    public const int MaxNodeCount = 5000;

    /// <summary>单个工作流的连线数量上限。</summary>
    public const int MaxEdgeCount = 20000;

    public static DagAnalysisResult Analyze(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        var errors = new List<string>();

        if (workflow.Nodes.Count > MaxNodeCount)
        {
            return Invalid(new List<string>
            {
                $"工作流节点数 {workflow.Nodes.Count} 个，超过上限 {MaxNodeCount} 个。请拆分为子工作流后再运行。"
            });
        }

        if (workflow.Edges.Count > MaxEdgeCount)
        {
            return Invalid(new List<string>
            {
                $"工作流连线数 {workflow.Edges.Count} 条，超过上限 {MaxEdgeCount} 条。请精简连线或拆分为子工作流。"
            });
        }

        var nodes = new Dictionary<string, NodeDefinition>(StringComparer.Ordinal);

        if (workflow.Nodes.Count == 0)
        {
            errors.Add("工作流没有节点");
        }

        foreach (var node in workflow.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id))
            {
                errors.Add($"节点“{node.Name}”缺少 Id");
                continue;
            }

            if (!nodes.TryAdd(node.Id, node))
            {
                errors.Add($"节点 Id 重复：{node.Id}");
            }
        }

        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        var adjacency = nodes.Keys.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        var indegree = nodes.Keys.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        var seenEdges = new HashSet<string>(StringComparer.Ordinal);

        foreach (var edge in workflow.Edges)
        {
            var source = workflow.FindNode(edge.SourceNodeId);
            var target = workflow.FindNode(edge.TargetNodeId);

            if (source is null)
            {
                errors.Add($"连线引用了不存在的源节点：{edge.SourceNodeId}");
                continue;
            }

            if (target is null)
            {
                errors.Add($"连线引用了不存在的目标节点：{edge.TargetNodeId}");
                continue;
            }

            if (edge.SourceNodeId == edge.TargetNodeId)
            {
                errors.Add($"节点“{source.Name}”存在自环连线");
                continue;
            }

            var key = $"{edge.SourceNodeId}|{edge.SourcePort}|{edge.TargetNodeId}|{edge.TargetPort}";
            if (!seenEdges.Add(key))
            {
                continue;
            }

            adjacency[edge.SourceNodeId].Add(edge.TargetNodeId);
            indegree[edge.TargetNodeId]++;
        }

        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        var levelOf = nodes.Keys.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var node in workflow.Nodes)
        {
            if (indegree[node.Id] == 0)
            {
                queue.Enqueue(node.Id);
            }
        }

        var processed = 0;
        var topologicalIds = new List<string>(nodes.Count);

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            processed++;
            topologicalIds.Add(id);

            foreach (var next in adjacency[id])
            {
                if (levelOf[next] < levelOf[id] + 1)
                {
                    levelOf[next] = levelOf[id] + 1;
                }

                indegree[next]--;
                if (indegree[next] == 0)
                {
                    queue.Enqueue(next);
                }
            }
        }

        if (processed != nodes.Count)
        {
            var cycleNodes = workflow.Nodes
                .Where(n => !topologicalIds.Contains(n.Id))
                .Select(n => string.IsNullOrWhiteSpace(n.Name) ? n.Id : n.Name);
            errors.Add("工作流存在环，无法执行。涉及节点：" + string.Join("、", cycleNodes));
            return Invalid(errors);
        }

        var levels = workflow.Nodes
            .GroupBy(n => levelOf[n.Id])
            .OrderBy(g => g.Key)
            .Select(g => (IReadOnlyList<NodeDefinition>)g.ToList())
            .ToList();

        var order = levels.SelectMany(l => l).ToList();

        return new DagAnalysisResult
        {
            Order = order,
            Levels = levels,
            Errors = Array.Empty<string>()
        };
    }

    /// <summary>返回节点的所有上游节点 Id（不包含自身）。</summary>
    public static IReadOnlySet<string> GetUpstreamNodeIds(WorkflowDefinition workflow, string nodeId)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(nodeId);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var edge in workflow.Edges.Where(e => e.TargetNodeId == current))
            {
                if (result.Add(edge.SourceNodeId))
                {
                    pending.Push(edge.SourceNodeId);
                }
            }
        }

        return result;
    }

    /// <summary>返回节点的所有下游节点 Id（不包含自身）。</summary>
    public static IReadOnlySet<string> GetDownstreamNodeIds(WorkflowDefinition workflow, string nodeId)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(nodeId);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var edge in workflow.Edges.Where(e => e.SourceNodeId == current))
            {
                if (result.Add(edge.TargetNodeId))
                {
                    pending.Push(edge.TargetNodeId);
                }
            }
        }

        return result;
    }

    private static DagAnalysisResult Invalid(List<string> errors)
        => new()
        {
            Errors = errors,
            Order = Array.Empty<NodeDefinition>(),
            Levels = Array.Empty<IReadOnlyList<NodeDefinition>>()
        };
}
