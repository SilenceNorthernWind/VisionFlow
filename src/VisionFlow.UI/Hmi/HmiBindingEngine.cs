using System.Windows.Media.Imaging;
using Prism.Events;
using VisionFlow.Core.Models;
using VisionFlow.UI.Events;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Hmi;

/// <summary>一次绑定求值的结果：文本、数值、布尔、图像、表格行，控件按需取用。</summary>
public sealed class HmiRuntimeValue
{
    public object? Raw { get; init; }

    public string Text { get; init; } = string.Empty;

    public double Number { get; init; }

    public bool Flag { get; init; }

    public BitmapSource? Image { get; init; }

    public IReadOnlyList<KeyValuePair<string, string>>? Rows { get; init; }

    public static HmiRuntimeValue Empty { get; } = new();
}

/// <summary>
/// 绑定管理器：订阅运行时事件，把节点输出/参数/指标/预览推送给界面控件；
/// 同时负责把输入控件写回节点参数，并按配置触发重跑。
/// </summary>
public sealed class HmiBindingEngine : IDisposable
{
    private sealed record Sink(HmiControlModel Control, Action<HmiRuntimeValue> Apply);

    private readonly WorkflowDocument _document;
    private readonly IEventAggregator _events;
    private readonly Func<Task> _runWorkflow;
    private readonly Func<string, Task> _runNode;
    private readonly Func<bool> _isRunning;
    private readonly Dictionary<string, Sink> _sinks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NodeExecutionState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BitmapSource?> _previews = new(StringComparer.Ordinal);
    private readonly SubscriptionToken _nodeToken;
    private readonly SubscriptionToken _statusToken;
    private readonly SubscriptionToken _completedToken;
    private bool _disposed;

    public HmiBindingEngine(
        WorkflowDocument document,
        IEventAggregator events,
        Func<Task> runWorkflow,
        Func<string, Task> runNode,
        Func<bool> isRunning)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _runWorkflow = runWorkflow ?? throw new ArgumentNullException(nameof(runWorkflow));
        _runNode = runNode ?? throw new ArgumentNullException(nameof(runNode));
        _isRunning = isRunning ?? (() => false);

        _nodeToken = _events.GetEvent<NodeStateEvent>().Subscribe(OnNodeState, ThreadOption.UIThread);
        _statusToken = _events.GetEvent<RunStatusEvent>().Subscribe(_ => RefreshAll(), ThreadOption.UIThread);
        _completedToken = _events.GetEvent<RunCompletedEvent>().Subscribe(_ => RefreshAll(), ThreadOption.UIThread);
    }

    public int SinkCount => _sinks.Count;

    public void Register(HmiControlModel control, Action<HmiRuntimeValue> apply)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(apply);

        _sinks[control.Id] = new Sink(control, apply);
        apply(Resolve(control));
    }

    public void Unregister(string controlId)
    {
        _sinks.Remove(controlId);
    }

    public void UnregisterAll()
    {
        _sinks.Clear();
        _states.Clear();
        _previews.Clear();
    }

    public void RefreshAll()
    {
        foreach (var sink in _sinks.Values.ToList())
        {
            sink.Apply(Resolve(sink.Control));
        }
    }

    /// <summary>把输入控件的文本写回节点参数；配置了自动运行时再触发一次运行。</summary>
    public async Task WriteParameterAsync(HmiControlModel control, string? text)
    {
        var binding = control.Binding;
        if (binding.Direction != HmiBindingDirection.Input)
        {
            return;
        }

        var node = FindNode(binding.NodeId);
        if (node is null || string.IsNullOrWhiteSpace(binding.Key))
        {
            return;
        }

        var normalized = HmiDataConverter.NormalizeParameterText(node, binding.Key, text);
        node.Model.Parameters[binding.Key] = normalized;
        node.NotifyChanged();

        PushControl(control);

        if (binding.AutoRun && !_isRunning())
        {
            await ExecuteAsync(binding).ConfigureAwait(true);
        }
    }

    /// <summary>执行命令绑定：运行整个流程，或运行到绑定的节点。</summary>
    public async Task ExecuteAsync(HmiBinding binding)
    {
        if (_isRunning())
        {
            return;
        }

        if (binding.TriggerScope == HmiTriggerScope.Node && !string.IsNullOrWhiteSpace(binding.NodeId))
        {
            await _runNode(binding.NodeId).ConfigureAwait(true);
        }
        else
        {
            await _runWorkflow().ConfigureAwait(true);
        }

        RefreshAll();
    }

    public HmiRuntimeValue Resolve(HmiControlModel control)
    {
        var binding = control.Binding;
        if (binding.Direction == HmiBindingDirection.Command)
        {
            return new HmiRuntimeValue { Text = "就绪", Flag = true };
        }

        var node = FindNode(binding.NodeId);

        switch (binding.Source)
        {
            case HmiBindingSource.Preview:
            {
                var image = _previews.TryGetValue(binding.NodeId, out var cached) && cached is not null
                    ? cached
                    : node?.PreviewBitmap;
                return new HmiRuntimeValue
                {
                    Raw = image,
                    Image = image,
                    Text = image is null ? "无图像" : string.Empty,
                    Flag = image is not null
                };
            }
            case HmiBindingSource.Status:
            {
                var status = (_states.TryGetValue(binding.NodeId, out var state) ? state.Status : (NodeRunStatus?)null)
                             ?? node?.Status
                             ?? NodeRunStatus.Idle;
                return new HmiRuntimeValue
                {
                    Raw = status,
                    Text = StatusText(status),
                    Number = (int)status,
                    Flag = status == NodeRunStatus.Succeeded
                };
            }
            case HmiBindingSource.Metric:
            {
                object? raw = null;
                if (_states.TryGetValue(binding.NodeId, out var state)
                    && state.Metrics.TryGetValue(binding.Key, out var metric))
                {
                    raw = metric;
                }
                else if (node?.Metrics.FirstOrDefault(m =>
                             string.Equals(m.Name, binding.Key, StringComparison.OrdinalIgnoreCase)) is { } item)
                {
                    raw = item.Value;
                }

                return FromScalar(raw, binding, control.Digits);
            }
            case HmiBindingSource.Parameter:
            {
                var text = node?.Model.GetParameter(binding.Key, string.Empty) ?? string.Empty;
                var number = HmiDataConverter.ToDouble(text);
                return new HmiRuntimeValue
                {
                    Raw = text,
                    Text = string.Concat(binding.Prefix, text, binding.Suffix),
                    Number = number,
                    Flag = Math.Abs(number) > 1e-9
                };
            }
            default:
            {
                var outputs = OutputsOf(binding.NodeId);
                if (string.IsNullOrWhiteSpace(binding.Key))
                {
                    var rows = outputs
                        .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(kv => new KeyValuePair<string, string>(kv.Key, OutputItem.Format(kv.Value)))
                        .ToList();
                    return new HmiRuntimeValue
                    {
                        Raw = outputs,
                        Rows = rows,
                        Text = rows.Count == 0 ? string.Empty : string.Join("; ", rows.Select(r => $"{r.Key}={r.Value}")),
                        Number = rows.Count,
                        Flag = rows.Count > 0
                    };
                }

                if (outputs.TryGetValue(binding.Key, out var value) && value is not null)
                {
                    return FromScalar(value, binding, control.Digits);
                }

                // 参数与端口同名时回退到参数，方便“输入即显示当前值”。
                if (node is not null
                    && node.Model.Parameters.TryGetValue(binding.Key, out var parameterText))
                {
                    return FromScalar(parameterText, binding, control.Digits);
                }

                return new HmiRuntimeValue { Text = binding.Prefix + binding.Suffix };
            }
        }
    }

    private void PushControl(HmiControlModel control)
    {
        if (_sinks.TryGetValue(control.Id, out var sink))
        {
            sink.Apply(Resolve(control));
        }
    }

    private void OnNodeState(NodeStateMessage message)
    {
        if (message.State is not null)
        {
            _states[message.NodeId] = message.State;
        }

        if (message.Preview is not null)
        {
            _previews[message.NodeId] = message.Preview;
        }

        foreach (var sink in _sinks.Values)
        {
            if (string.Equals(sink.Control.Binding.NodeId, message.NodeId, StringComparison.Ordinal))
            {
                sink.Apply(Resolve(sink.Control));
            }
        }
    }

    private IReadOnlyDictionary<string, object?> OutputsOf(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return new Dictionary<string, object?>();
        }

        if (_states.TryGetValue(nodeId, out var state) && state.Outputs.Count > 0)
        {
            return state.Outputs;
        }

        var node = FindNode(nodeId);
        if (node is null)
        {
            return new Dictionary<string, object?>();
        }

        return node.ResultOutputs.ToDictionary(o => o.Port, o => o.RawValue, StringComparer.OrdinalIgnoreCase);
    }

    private NodeViewModel? FindNode(string? nodeId)
        => string.IsNullOrWhiteSpace(nodeId)
            ? null
            : _document.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));

    private static HmiRuntimeValue FromScalar(object? raw, HmiBinding binding, int digits)
        => new()
        {
            Raw = raw,
            Text = HmiDataConverter.Format(raw, binding.Converter, digits, binding.Prefix, binding.Suffix),
            Number = HmiDataConverter.ToDouble(raw),
            Flag = HmiDataConverter.ToBoolean(raw)
        };

    public static string StatusText(NodeRunStatus status) => status switch
    {
        NodeRunStatus.Waiting => "等待",
        NodeRunStatus.Running => "运行中",
        NodeRunStatus.Succeeded => "OK",
        NodeRunStatus.Failed => "NG",
        NodeRunStatus.Skipped => "跳过",
        NodeRunStatus.Paused => "断点",
        NodeRunStatus.Cancelled => "取消",
        _ => "就绪"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _events.GetEvent<NodeStateEvent>().Unsubscribe(_nodeToken);
        _events.GetEvent<RunStatusEvent>().Unsubscribe(_statusToken);
        _events.GetEvent<RunCompletedEvent>().Unsubscribe(_completedToken);
    }
}