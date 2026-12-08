using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace VisionFlow.Core.Diagnostics;

/// <summary>
/// 一次耗时埋点。StartMs 为相对采样起点的毫秒数，DurationMs 为独占耗时。
/// 通过 Parent/Children 组成调用树，用于火焰图渲染。
/// </summary>
public sealed class PerfSpan
{
    internal PerfSpan(string name, string category, string? runId, string? nodeId, double startMs, int threadId, PerfSpan? parent)
    {
        Name = name;
        Category = category;
        RunId = runId;
        NodeId = nodeId;
        StartMs = startMs;
        ThreadId = threadId;
        Parent = parent;
        Depth = parent is null ? 0 : parent.Depth + 1;
    }

    public string Name { get; }

    public string Category { get; }

    public string? RunId { get; }

    public string? NodeId { get; }

    public double StartMs { get; }

    public double DurationMs { get; internal set; }

    public int ThreadId { get; }

    public int Depth { get; internal set; }

    public PerfSpan? Parent { get; }

    public List<PerfSpan> Children { get; } = new();

    public double EndMs => StartMs + DurationMs;

    public bool IsRoot => Parent is null;

    public override string ToString() => $"{Name} [{Category}] {DurationMs:0.###}ms";
}

/// <summary>性能采样快照：所有 span 与采样起止时间。</summary>
public sealed class PerfSnapshot
{
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.Now;

    public double OriginMs { get; init; }

    public double TotalMs { get; init; }

    public IReadOnlyList<PerfSpan> Spans { get; init; } = Array.Empty<PerfSpan>();

    public IReadOnlyList<PerfSpan> Roots => Spans.Where(s => s.IsRoot).ToList();

    public int ThreadCount => Spans.Select(s => s.ThreadId).Distinct().Count();

    public double SumDurationMs(string category)
        => Spans.Where(s => string.Equals(s.Category, category, StringComparison.OrdinalIgnoreCase))
            .Sum(s => s.DurationMs);

    public IReadOnlyList<(string Name, string Category, double DurationMs, int Count)> Aggregate()
        => Spans.GroupBy(s => (s.Name, s.Category))
            .Select(g => (g.Key.Name, g.Key.Category, g.Sum(s => s.DurationMs), g.Count()))
            .OrderByDescending(t => t.Item3)
            .ToList();
}

/// <summary>
/// 轻量级进程内性能追踪器。引擎、渲染管线与 UI 合并器通过 Begin/Dispose 记录 span，
/// 性能面板读取快照绘制火焰图并导出 JSON。单次记录开销很低（Stopwatch 刻度 + 链表挂接）。
/// </summary>
public static class PerfTrace
{
    private static readonly object Sync = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly ConcurrentQueue<PerfSpan> Completed = new();
    private static readonly AsyncLocal<PerfSpan?> CurrentSpan = new();

    private sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class SpanScope : IDisposable
    {
        private readonly PerfSpan _span;
        private readonly PerfSpan? _parent;
        private bool _disposed;

        public SpanScope(PerfSpan span, PerfSpan? parent)
        {
            _span = span;
            _parent = parent;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _span.DurationMs = NowMs - _span.StartMs;
            _parent?.Children.Add(_span);
            Completed.Enqueue(_span);

            if (Completed.Count > MaxSpans)
            {
                // 直接丢弃最早的一批，保证长时间运行时内存有界。
                var drop = Math.Max(1, Completed.Count - MaxSpans);
                for (var i = 0; i < drop && Completed.TryDequeue(out _); i++)
                {
                }
            }

            CurrentSpan.Value = _parent;
        }
    }

    /// <summary>是否记录。关闭后 Begin 返回空实现，不产生任何分配。</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>保留的最大 span 数，超出后按 FIFO 丢弃。</summary>
    public static int MaxSpans { get; set; } = 20_000;

    /// <summary>当前采样时钟（毫秒），用于掐点。</summary>
    public static double NowMs => Clock.Elapsed.TotalMilliseconds;

    /// <summary>当前逻辑调用链的父 span；跨线程/异步由 AsyncLocal 自动流动。</summary>
    public static PerfSpan? Current => CurrentSpan.Value;

    public static IDisposable Begin(string name, string category = "app", string? runId = null, string? nodeId = null)
    {
        if (!Enabled) return NoopScope.Instance;

        var parent = CurrentSpan.Value;
        var span = new PerfSpan(
            name,
            category,
            runId ?? parent?.RunId,
            nodeId ?? parent?.NodeId,
            NowMs,
            Environment.CurrentManagedThreadId,
            parent);
        CurrentSpan.Value = span;
        return new SpanScope(span, parent);
    }

    /// <summary>清空所有采样（一般在新一轮运行开始时调用）。</summary>
    public static void Reset()
    {
        while (Completed.TryDequeue(out _))
        {
        }

        CurrentSpan.Value = null;
    }

    /// <summary>获取一份线程安全的快照。startMs 为快照内最早 span 的时间。</summary>
    public static PerfSnapshot Snapshot()
    {
        var spans = Completed.ToArray();
        var start = spans.Length == 0 ? 0 : spans.Min(s => s.StartMs);
        var end = spans.Length == 0 ? 0 : spans.Max(s => s.EndMs);

        return new PerfSnapshot
        {
            CapturedAt = DateTimeOffset.Now,
            OriginMs = start,
            TotalMs = Math.Max(0, end - start),
            Spans = spans
        };
    }

    /// <summary>按 Chrome Trace 兼容的简化 JSON 结构导出，便于外部查看器打开。</summary>
    public static string ToJson(PerfSnapshot snapshot)
    {
        var builder = new StringBuilder();
        builder.Append('{');
        builder.Append("\"capturedAt\":").Append(JsonSerializer.Serialize(snapshot.CapturedAt));
        builder.Append(",\"totalMs\":").Append(snapshot.TotalMs.ToString("0.###"));

        builder.Append(",\"events\":[");
        var first = true;
        foreach (var span in snapshot.Spans.OrderBy(s => s.StartMs))
        {
            if (!first) builder.Append(',');
            first = false;

            builder.Append('{');
            builder.Append("\"name\":").Append(JsonSerializer.Serialize(span.Name));
            builder.Append(",\"cat\":").Append(JsonSerializer.Serialize(span.Category));
            builder.Append(",\"ph\":\"X\"");
            builder.Append(",\"ts\":").Append((span.StartMs * 1000).ToString("0"));
            builder.Append(",\"dur\":").Append((span.DurationMs * 1000).ToString("0"));
            builder.Append(",\"pid\":1");
            builder.Append(",\"tid\":").Append(span.ThreadId);
            builder.Append(",\"depth\":").Append(span.Depth);
            if (!string.IsNullOrEmpty(span.RunId))
            {
                builder.Append(",\"runId\":").Append(JsonSerializer.Serialize(span.RunId));
            }

            if (!string.IsNullOrEmpty(span.NodeId))
            {
                builder.Append(",\"nodeId\":").Append(JsonSerializer.Serialize(span.NodeId));
            }

            builder.Append('}');
        }

        builder.Append("]}");
        return builder.ToString();
    }
}
