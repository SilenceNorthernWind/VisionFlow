using VisionFlow.Core.Models;

namespace VisionFlow.Core.Abstractions;

public sealed class WorkflowSummary
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public int NodeCount { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public interface IWorkflowRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(WorkflowDefinition workflow, CancellationToken cancellationToken = default);

    Task<WorkflowDefinition?> GetAsync(string workflowId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkflowSummary>> ListAsync(CancellationToken cancellationToken = default);

    Task DeleteAsync(string workflowId, CancellationToken cancellationToken = default);
}

public interface IRunHistoryRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(RunSummary summary, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RunSummary>> ListAsync(int limit = 50, CancellationToken cancellationToken = default);

    Task<RunSummary?> GetAsync(string runId, CancellationToken cancellationToken = default);
}

public interface ICheckpointStore
{
    Task SaveAsync(RunCheckpoint checkpoint, CancellationToken cancellationToken = default);

    Task<RunCheckpoint?> LoadAsync(string runId, CancellationToken cancellationToken = default);

    Task DeleteAsync(string runId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ListIncompleteRunIdsAsync(CancellationToken cancellationToken = default);
}

/// <summary>检查点中的图像落盘/恢复抽象，由算法层的 OpenCV 实现。</summary>
public interface IRunArtifactStore
{
    bool CanStore(object? value);

    Task<string> SaveAsync(string runId, string nodeId, string port, object value, CancellationToken cancellationToken = default);

    Task<object?> LoadAsync(string artifactPath, CancellationToken cancellationToken = default);
}
