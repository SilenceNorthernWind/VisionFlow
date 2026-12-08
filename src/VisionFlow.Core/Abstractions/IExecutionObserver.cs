using VisionFlow.Core.Models;

namespace VisionFlow.Core.Abstractions;

/// <summary>执行观察者。调度器只通过该接口对外汇报，不依赖具体 UI 框架。</summary>
public interface IExecutionObserver
{
    void OnRunStarted(RunContext context);

    void OnRunProgress(RunContext context, double progress, string message);

    void OnNodeStateChanged(RunContext context, NodeExecutionState state);

    void OnNodeProgress(RunContext context, string nodeId, double progress, string? message);

    void OnLog(RunContext context, string level, string message);

    void OnRunCompleted(RunContext context, RunSummary summary);
}

public sealed class RunContext
{
    public string RunId { get; init; } = string.Empty;

    public WorkflowDefinition Workflow { get; init; } = new();

    public bool IsResume { get; init; }

    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
}

public abstract class ExecutionObserverBase : IExecutionObserver
{
    public virtual void OnRunStarted(RunContext context) { }

    public virtual void OnRunProgress(RunContext context, double progress, string message) { }

    public virtual void OnNodeStateChanged(RunContext context, NodeExecutionState state) { }

    public virtual void OnNodeProgress(RunContext context, string nodeId, double progress, string? message) { }

    public virtual void OnLog(RunContext context, string level, string message) { }

    public virtual void OnRunCompleted(RunContext context, RunSummary summary) { }
}
