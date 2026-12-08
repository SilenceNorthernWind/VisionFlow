using VisionFlow.Core.Models;

namespace VisionFlow.Engine.Runtime;

public sealed class NodeStateChangedEventArgs : EventArgs
{
    public string RunId { get; init; } = string.Empty;

    public NodeExecutionState State { get; init; } = new();
}

public sealed class NodeProgressEventArgs : EventArgs
{
    public string RunId { get; init; } = string.Empty;

    public string NodeId { get; init; } = string.Empty;

    public double Progress { get; init; }

    public string? Message { get; init; }
}

public sealed class RunProgressEventArgs : EventArgs
{
    public string RunId { get; init; } = string.Empty;

    public double Progress { get; init; }

    public string Message { get; init; } = string.Empty;
}

public sealed class RunStatusChangedEventArgs : EventArgs
{
    public string RunId { get; init; } = string.Empty;

    public RunStatus Status { get; init; }

    public string? Message { get; init; }
}

public sealed class RunCompletedEventArgs : EventArgs
{
    public RunSummary Summary { get; init; } = new();
}

public sealed class EngineLogEventArgs : EventArgs
{
    public string RunId { get; init; } = string.Empty;

    public string Level { get; init; } = "INFO";

    public string Message { get; init; } = string.Empty;

    public DateTimeOffset Time { get; init; } = DateTimeOffset.Now;
}
