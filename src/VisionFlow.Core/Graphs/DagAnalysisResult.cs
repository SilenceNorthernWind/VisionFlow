namespace VisionFlow.Core.Graphs;

using VisionFlow.Core.Models;

/// <summary>DAG 分析结果：拓扑执行顺序、按层分组、错误列表。</summary>
public sealed class DagAnalysisResult
{
    public IReadOnlyList<NodeDefinition> Order { get; init; } = Array.Empty<NodeDefinition>();

    public IReadOnlyList<IReadOnlyList<NodeDefinition>> Levels { get; init; } = Array.Empty<IReadOnlyList<NodeDefinition>>();

    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();

    public bool IsValid => Errors.Count == 0;

    public int MaxLevelIndex => Levels.Count - 1;
}
