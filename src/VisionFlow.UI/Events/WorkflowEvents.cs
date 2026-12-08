using Prism.Events;
using VisionFlow.Core.Models;
using VisionFlow.Data.Logging;

namespace VisionFlow.UI.Events;

public sealed class RunStatusMessage
{
    public string RunId { get; init; } = string.Empty;

    public RunStatus Status { get; init; }

    public string? Message { get; init; }
}

public sealed class NodeStateMessage
{
    public string RunId { get; init; } = string.Empty;

    public string NodeId { get; init; } = string.Empty;

    public NodeExecutionState State { get; init; } = new();

    public System.Windows.Media.Imaging.BitmapSource? Preview { get; init; }

    /// <summary>节点执行前的输入图像（原始图）。</summary>
    public System.Windows.Media.Imaging.BitmapSource? InputPreview { get; init; }
}

public sealed class NodeProgressMessage
{
    public string RunId { get; init; } = string.Empty;

    public string NodeId { get; init; } = string.Empty;

    public double Progress { get; init; }
}

public sealed class RunProgressMessage
{
    public string RunId { get; init; } = string.Empty;

    public double Progress { get; init; }

    public string Message { get; init; } = string.Empty;
}

public sealed class RunStatusEvent : PubSubEvent<RunStatusMessage> { }

public sealed class NodeStateEvent : PubSubEvent<NodeStateMessage> { }

public sealed class NodeProgressEvent : PubSubEvent<NodeProgressMessage> { }

public sealed class RunProgressEvent : PubSubEvent<RunProgressMessage> { }

public sealed class RunCompletedEvent : PubSubEvent<RunSummary> { }

public sealed class LogEvent : PubSubEvent<LogEntry> { }
