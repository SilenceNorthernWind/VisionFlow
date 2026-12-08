using log4net.Appender;
using log4net.Core;

namespace VisionFlow.Data.Logging;

public sealed class LogEntry
{
    public DateTimeOffset Time { get; set; } = DateTimeOffset.Now;

    public string Level { get; set; } = "INFO";

    public string Logger { get; set; } = "VisionFlow";

    public string Message { get; set; } = string.Empty;

    public string? Exception { get; set; }

    public string Display => $"{Time:HH:mm:ss.fff}  [{Level}]  {Message}";
}

/// <summary>把 log4net 日志转发给 UI，实现日志面板实时刷新。</summary>
public sealed class UiLogAppender : AppenderSkeleton
{
    public event EventHandler<LogEntry>? LogAppended;

    protected override void Append(LoggingEvent loggingEvent)
    {
        var entry = new LogEntry
        {
            Time = loggingEvent.TimeStamp,
            Level = loggingEvent.Level?.Name ?? "INFO",
            Logger = loggingEvent.LoggerName,
            Message = loggingEvent.RenderedMessage,
            Exception = loggingEvent.ExceptionObject?.ToString()
        };

        LogAppended?.Invoke(this, entry);
    }
}
