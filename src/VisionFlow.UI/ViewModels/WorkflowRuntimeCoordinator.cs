using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Prism.Events;
using Prism.Mvvm;
using VisionFlow.Core.Diagnostics;
using VisionFlow.Core.Models;
using VisionFlow.Engine;
using VisionFlow.Engine.Runtime;
using VisionFlow.UI.Events;
using VisionFlow.UI.Imaging;
using VisionFlow.UI.Localization;
using VisionFlow.UI.Services;

namespace VisionFlow.UI.ViewModels;

/// <summary>
/// 把引擎事件换算成 UI 状态：节点状态/进度/预览实时回写到画布，并向 Prism 事件总线广播。
/// 引擎回调发生在后台线程，这里统一切回 UI 线程后再更新绑定集合。
/// </summary>
public sealed class WorkflowRuntimeCoordinator : BindableBase, IDisposable
{
    private readonly WorkflowEngine _engine;
    private readonly WorkflowDocument _document;
    private readonly IEventAggregator _events;
    private readonly Dispatcher _dispatcher;
    private readonly PreviewPipeline _previewPipeline;
    private readonly ConcurrentDictionary<string, PendingNodeState> _pendingStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NodeProgressEventArgs> _pendingProgress = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _latestGeneration = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _pumpTimer;
    private long _generation;

    private RunStatus _status = RunStatus.Idle;
    private string _statusMessage = Loc.T("status.idle");
    private string? _statusMessageKey = "status.idle";
    private object?[] _statusMessageArgs = Array.Empty<object?>();
    private string? _runId;
    private double _progress;
    private RunSummary? _lastSummary;
    private Dictionary<string, IReadOnlyDictionary<string, object?>> _lastOutputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object?> _sharedVariables = new(StringComparer.OrdinalIgnoreCase);
    private bool _parallelMode;
    private bool _honorBreakpoints = true;
    private bool _disposed;

    public WorkflowRuntimeCoordinator(
        WorkflowEngine engine,
        WorkflowDocument document,
        IEventAggregator events)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        _engine.RunStatusChanged += OnEngineRunStatusChanged;
        _engine.NodeStateChanged += OnEngineNodeStateChanged;
        _engine.NodeProgressChanged += OnEngineNodeProgressChanged;
        _engine.RunProgressChanged += OnEngineRunProgressChanged;
        _engine.RunCompleted += OnEngineRunCompleted;

        // 响应式数据流：引擎事件先落到共享队列，UI 每 40ms 合并一次，
        // 预览转码在后台有限并发执行，避免高频事件把 Dispatcher 排队打爆。
        _previewPipeline = new PreviewPipeline(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        _pumpTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _pumpTimer.Tick += (_, _) => Pump();
        _pumpTimer.Start();

        // 切换语言时把仍然由资源键驱动的状态文案重新渲染一次。
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            if (_statusMessageKey is null) return;
            _statusMessage = Loc.T(_statusMessageKey, _statusMessageArgs);
            RaisePropertyChanged(nameof(StatusMessage));
            RaisePropertyChanged(nameof(LastRunText));
        };
    }

    public event EventHandler? StateChanged;

    public RunStatus Status => _status;

    public string StatusText => Loc.T(_status switch
    {
        RunStatus.Running => "status.running",
        RunStatus.Paused => "status.paused",
        RunStatus.Completed => "status.completed",
        RunStatus.Failed => "status.failed",
        RunStatus.Cancelled => "status.cancelled",
        _ => "status.idle"
    });

    public string StatusMessage => _statusMessage;

    public string? RunId
    {
        get => _runId;
        private set
        {
            if (SetProperty(ref _runId, value))
            {
                RaisePropertyChanged(nameof(HasResumableRun));
            }
        }
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public RunSummary? LastSummary
    {
        get => _lastSummary;
        private set
        {
            if (SetProperty(ref _lastSummary, value))
            {
                RaisePropertyChanged(nameof(LastRunText));
                RaisePropertyChanged(nameof(HasResumableRun));
            }
        }
    }

    public string LastRunText => _lastSummary is null
        ? Loc.T("status.lastrun.none")
        : Loc.T("status.lastrun.summary",
            _lastSummary.Status,
            _lastSummary.DurationMs,
            _lastSummary.SucceededCount,
            _lastSummary.FailedCount,
            _lastSummary.SkippedCount);

    public bool IsRunning => _status is RunStatus.Running or RunStatus.Paused;

    public bool IsPaused => _status == RunStatus.Paused;

    public bool CanRun => !IsRunning;

    public bool CanPause => _status == RunStatus.Running;

    public bool CanResume => _status == RunStatus.Paused;

    public bool CanStop => IsRunning;

    /// <summary>上一次运行未正常完成且存在检查点时，允许续跑。</summary>
    public bool HasResumableRun => !IsRunning
                                   && !string.IsNullOrWhiteSpace(_runId)
                                   && _lastSummary is not null
                                   && _lastSummary.Status is RunStatus.Failed or RunStatus.Cancelled or RunStatus.Paused;

    public bool ParallelMode
    {
        get => _parallelMode;
        set => SetProperty(ref _parallelMode, value);
    }

    public bool HonorBreakpoints
    {
        get => _honorBreakpoints;
        set => SetProperty(ref _honorBreakpoints, value);
    }

    public async Task<RunSummary?> RunAsync(
        bool resume,
        string? runId = null,
        CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return null;
        }

        var effectiveRunId = resume ? runId ?? _runId : Guid.NewGuid().ToString("N");
        if (resume && string.IsNullOrWhiteSpace(effectiveRunId))
        {
            SetLocalStatusKey(RunStatus.Failed, 0, "status.nocheckpoint");
            return null;
        }

        ClearPending();
        _document.ResetRunStates();
        if (!resume)
        {
            // 完整运行从干净的变量开始；单步调试/单节点运行则保留上次的变量。
            _sharedVariables.Clear();
        }

        RunId = effectiveRunId;
        SetLocalStatusKey(RunStatus.Running, 0, resume ? "status.resume" : "status.starting");

        var options = CreateOptions(effectiveRunId!);
        return await ExecuteCoreAsync(options, effectiveRunId!, resume, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>是否存在上次运行留下的中间结果，可用于单节点运行的输入。</summary>
    public bool HasCachedOutputs => _lastOutputs.Count > 0;

    /// <summary>读取某个节点上次运行某个端口的输出，供脚本编辑器测试运行等场景使用。</summary>
    public bool TryGetCachedOutput(string nodeId, string port, out object? value)
    {
        value = null;
        return _lastOutputs.TryGetValue(nodeId, out var outputs)
               && outputs.TryGetValue(port, out value);
    }

    /// <summary>
    /// 只运行指定节点。includeUpstream=false 时使用上次运行缓存的中间结果作为输入；
    /// includeUpstream=true 时连同其所有上游一起执行。
    /// </summary>
    public async Task<RunSummary?> RunNodeAsync(
        NodeViewModel node,
        bool includeUpstream,
        CancellationToken cancellationToken = default)
    {
        if (IsRunning || node is null)
        {
            return null;
        }

        // 单节点运行时只重置目标节点的界面状态，保留其他节点上次运行的预览，
        // 方便对照“本次输出”和“上次中间结果”。
        node.ResetRunState();

        var effectiveRunId = Guid.NewGuid().ToString("N");
        RunId = effectiveRunId;
        SetLocalStatusKey(
            RunStatus.Running,
            0,
            includeUpstream ? "status.runto" : "status.runsingle",
            node.Name);

        var options = CreateOptions(effectiveRunId);
        options.TargetNodeIds = new List<string> { node.Id };
        options.IncludeUpstreamNodes = includeUpstream;

        return await ExecuteCoreAsync(options, effectiveRunId, resume: false, cancellationToken).ConfigureAwait(true);
    }

    private RunOptions CreateOptions(string runId)
        => new()
        {
            RunId = runId,
            ExecuteIndependentNodesInParallel = ParallelMode,
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
            FailFast = true,
            HonorBreakpoints = HonorBreakpoints,
            PersistCheckpoint = true,
            SeedOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>(_lastOutputs, StringComparer.Ordinal),
            InitialSharedValues = new Dictionary<string, object?>(_sharedVariables, StringComparer.OrdinalIgnoreCase)
        };

    private async Task<RunSummary?> ExecuteCoreAsync(
        RunOptions options,
        string effectiveRunId,
        bool resume,
        CancellationToken cancellationToken)
    {
        try
        {
            var workflow = _document.BuildDefinition();
            var summary = resume
                ? await _engine.ResumeAsync(workflow, effectiveRunId, options, cancellationToken).ConfigureAwait(true)
                : await _engine.RunAsync(workflow, options, cancellationToken).ConfigureAwait(true);

            RememberOutputs(summary);
            RememberVariables();
            return summary;
        }
        catch (WorkflowValidationException ex)
        {
            PublishStatus(effectiveRunId, RunStatus.Failed, ex.Message);
            SetLocalStatus(RunStatus.Failed, ex.Message, Progress);
            return null;
        }
        catch (OperationCanceledException)
        {
            PublishStatus(effectiveRunId, RunStatus.Cancelled, Loc.T("status.cancelled.short"));
            SetLocalStatusKey(RunStatus.Cancelled, Progress, "status.cancelled.short");
            return null;
        }
        catch (Exception ex)
        {
            PublishStatus(effectiveRunId, RunStatus.Failed, ex.Message);
            SetLocalStatus(RunStatus.Failed, ex.Message, Progress);
            return null;
        }
    }

    private void RememberOutputs(RunSummary? summary)
    {
        if (summary is null) return;

        foreach (var node in summary.Nodes)
        {
            if (node.Status == NodeRunStatus.Succeeded && node.Outputs.Count > 0)
            {
                _lastOutputs[node.NodeId] = new Dictionary<string, object?>(node.Outputs, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>收集本次运行的变量（var: 前缀），让下一步单步调试可以从同一状态继续。</summary>
    private void RememberVariables()
    {
        foreach (var pair in _engine.LastSharedState)
        {
            if (pair.Key.StartsWith("var:", StringComparison.OrdinalIgnoreCase))
            {
                _sharedVariables[pair.Key] = pair.Value;
            }
        }
    }

    /// <summary>清空单步调试缓存，让流程从头开始使用真实上游结果。</summary>
    public void ResetCachedOutputs()
    {
        _lastOutputs.Clear();
        _sharedVariables.Clear();
    }

    public void Pause()
    {
        if (!_engine.IsRunning) return;
        _engine.Pause();
    }

    public void Resume()
    {
        if (_engine.Status != RunStatus.Paused) return;
        _engine.Resume();
    }

    public void Stop()
    {
        if (!_engine.IsRunning) return;
        _engine.Stop();
        StatusMessageChanged("status.stopping");
    }

    public void NotifyMessage(string message)
    {
        _statusMessageKey = null;
        _statusMessage = message;
        RaisePropertyChanged(nameof(StatusMessage));
    }

    private void OnEngineRunStatusChanged(object? sender, RunStatusChangedEventArgs e)
    {
        OnUi(() =>
        {
            if (!string.IsNullOrWhiteSpace(e.RunId))
            {
                RunId = e.RunId;
            }

            _status = e.Status;
            if (string.IsNullOrWhiteSpace(e.Message))
            {
                _statusMessageKey = StatusKeyFor(e.Status);
                _statusMessageArgs = Array.Empty<object?>();
                _statusMessage = Loc.T(_statusMessageKey);
            }
            else
            {
                _statusMessageKey = null;
                _statusMessage = e.Message!;
            }

            if (e.Status == RunStatus.Running && _progress >= 1)
            {
                _progress = 0;
            }

            NotifyAll();
            _events.GetEvent<RunStatusEvent>().Publish(new RunStatusMessage
            {
                RunId = e.RunId,
                Status = e.Status,
                Message = e.Message
            });
        });
    }

    private sealed class PendingNodeState
    {
        public NodeStateChangedEventArgs EventArgs { get; init; } = new();

        public object? Preview { get; init; }

        public object? InputPreview { get; init; }

        public bool OwnsPreview { get; init; }

        public bool OwnsInput { get; init; }

        public long Generation { get; init; }
    }

    private void OnEngineNodeStateChanged(object? sender, NodeStateChangedEventArgs e)
    {
        var nodeId = e.State.NodeId;
        if (string.IsNullOrEmpty(nodeId))
        {
            return;
        }

        var generation = Interlocked.Increment(ref _generation);
        _latestGeneration[nodeId] = generation;

        // 在引擎线程上立即克隆，之后后台转码与引擎释放 Mat 的时机彻底解耦。
        var preview = PreviewPipeline.CloneForRender(e.State.Preview, out var ownsPreview);
        var input = PreviewPipeline.CloneForRender(e.State.InputPreview, out var ownsInput);

        var pending = new PendingNodeState
        {
            EventArgs = e,
            Preview = preview,
            InputPreview = input,
            OwnsPreview = ownsPreview,
            OwnsInput = ownsInput,
            Generation = generation
        };

        if (_pendingStates.TryGetValue(nodeId, out var previous))
        {
            PreviewPipeline.DisposeOwned(previous.Preview, previous.OwnsPreview);
            PreviewPipeline.DisposeOwned(previous.InputPreview, previous.OwnsInput);
        }

        _pendingStates[nodeId] = pending;
    }

    private void OnEngineNodeProgressChanged(object? sender, NodeProgressEventArgs e)
    {
        // 进度只保留最新值，由合并器每帧刷新一次，避免每个进度回调都排队到 UI。
        _pendingProgress[e.NodeId] = e;
    }

    private void Pump()
    {
        if (_pendingStates.IsEmpty && _pendingProgress.IsEmpty)
        {
            return;
        }

        using var span = PerfTrace.Begin("UI 事件合并", "ui");

        foreach (var nodeId in _pendingStates.Keys.ToArray())
        {
            if (_pendingStates.TryRemove(nodeId, out var pending))
            {
                _ = RenderAndApplyAsync(pending);
            }
        }

        foreach (var nodeId in _pendingProgress.Keys.ToArray())
        {
            if (_pendingProgress.TryRemove(nodeId, out var progress))
            {
                ApplyProgress(progress);
            }
        }
    }

    private async Task RenderAndApplyAsync(PendingNodeState pending)
    {
        BitmapSource? preview = null;
        BitmapSource? inputPreview = null;

        try
        {
            var previewTask = _previewPipeline.ConvertAsync(
                pending.Preview, pending.OwnsPreview, PreviewOptions.MaxDimension);
            var inputTask = _previewPipeline.ConvertAsync(
                pending.InputPreview, pending.OwnsInput, PreviewOptions.MaxDimension);
            await Task.WhenAll(previewTask, inputTask).ConfigureAwait(false);
            preview = previewTask.Result;
            inputPreview = inputTask.Result;
        }
        catch
        {
            PreviewPipeline.DisposeOwned(pending.Preview, pending.OwnsPreview);
            PreviewPipeline.DisposeOwned(pending.InputPreview, pending.OwnsInput);
            return;
        }

        var nodeId = pending.EventArgs.State.NodeId;
        if (_latestGeneration.TryGetValue(nodeId, out var latest) && latest != pending.Generation)
        {
            // 已有更新状态排队，丢弃本次渲染结果，避免旧预览覆盖新状态。
            return;
        }

        OnUi(() =>
        {
            if (_latestGeneration.TryGetValue(nodeId, out latest) && latest != pending.Generation)
            {
                return;
            }

            ApplyNodeState(pending.EventArgs, preview, inputPreview);
        });
    }

    private void ApplyNodeState(NodeStateChangedEventArgs e, BitmapSource? preview, BitmapSource? inputPreview)
    {
        var node = _document.Nodes.FirstOrDefault(n => n.Id == e.State.NodeId);
        if (node is not null)
        {
            node.ApplyState(e.State, preview, inputPreview);
            if (e.State.Status is NodeRunStatus.Failed or NodeRunStatus.Paused)
            {
                _statusMessage = e.State.Error ?? e.State.Message ?? node.Name;
                RaisePropertyChanged(nameof(StatusMessage));
            }
        }

        _events.GetEvent<NodeStateEvent>().Publish(new NodeStateMessage
        {
            RunId = e.RunId,
            NodeId = e.State.NodeId,
            State = e.State,
            Preview = preview,
            InputPreview = inputPreview
        });
        RaiseStateChanged();
    }

    private void ApplyProgress(NodeProgressEventArgs e)
    {
        var node = _document.Nodes.FirstOrDefault(n => n.Id == e.NodeId);
        if (node is not null)
        {
            node.Progress = e.Progress;
            if (!string.IsNullOrWhiteSpace(e.Message))
            {
                node.Message = e.Message;
            }
        }

        _events.GetEvent<NodeProgressEvent>().Publish(new NodeProgressMessage
        {
            RunId = e.RunId,
            NodeId = e.NodeId,
            Progress = e.Progress
        });
    }

    private void ClearPending()
    {
        foreach (var pair in _pendingStates)
        {
            if (_pendingStates.TryRemove(pair.Key, out var pending))
            {
                PreviewPipeline.DisposeOwned(pending.Preview, pending.OwnsPreview);
                PreviewPipeline.DisposeOwned(pending.InputPreview, pending.OwnsInput);
            }
        }

        _pendingProgress.Clear();
        _latestGeneration.Clear();
    }

    private void OnEngineRunProgressChanged(object? sender, RunProgressEventArgs e)
    {
        OnUi(() =>
        {
            Progress = e.Progress;
            _statusMessage = e.Message;
            RaisePropertyChanged(nameof(StatusMessage));
            _events.GetEvent<RunProgressEvent>().Publish(new RunProgressMessage
            {
                RunId = e.RunId,
                Progress = e.Progress,
                Message = e.Message
            });
            RaiseStateChanged();
        });
    }

    private void OnEngineRunCompleted(object? sender, RunCompletedEventArgs e)
    {
        OnUi(() =>
        {
            Pump();
            LastSummary = e.Summary;
            RunId = e.Summary.RunId;
            _status = e.Summary.Status;
            if (string.IsNullOrWhiteSpace(e.Summary.Error))
            {
                _statusMessageKey = "status.run.end";
                _statusMessageArgs = new object?[]
                {
                    e.Summary.SucceededCount,
                    e.Summary.FailedCount,
                    e.Summary.SkippedCount
                };
                _statusMessage = Loc.T(_statusMessageKey, _statusMessageArgs);
            }
            else
            {
                _statusMessageKey = null;
                _statusMessage = e.Summary.Error;
            }

            Progress = 1;

            NotifyAll();
            _events.GetEvent<RunCompletedEvent>().Publish(e.Summary);
        });
    }

    private void SetLocalStatus(RunStatus status, string message, double progress)
    {
        _statusMessageKey = null;
        _statusMessage = message;
        ApplyLocalStatus(status, progress);
    }

    private void SetLocalStatusKey(RunStatus status, double progress, string key, params object?[] args)
    {
        _statusMessageKey = key;
        _statusMessageArgs = args;
        _statusMessage = Loc.T(key, args);
        ApplyLocalStatus(status, progress);
    }

    private void ApplyLocalStatus(RunStatus status, double progress)
    {
        _status = status;
        _progress = progress;
        NotifyAll();
        PublishStatus(RunId ?? string.Empty, status, _statusMessage);
    }

    private void StatusMessageChanged(string key)
    {
        _statusMessageKey = key;
        _statusMessageArgs = Array.Empty<object?>();
        _statusMessage = Loc.T(key);
        RaisePropertyChanged(nameof(StatusMessage));
        RaiseStateChanged();
    }

    private void PublishStatus(string runId, RunStatus status, string? message)
        => _events.GetEvent<RunStatusEvent>().Publish(new RunStatusMessage
        {
            RunId = runId,
            Status = status,
            Message = message
        });

    private static string StatusKeyFor(RunStatus status) => status switch
    {
        RunStatus.Running => "status.running.short",
        RunStatus.Paused => "status.paused",
        RunStatus.Completed => "status.completed.short",
        RunStatus.Failed => "status.failed.short",
        RunStatus.Cancelled => "status.cancelled.short",
        _ => "status.idle"
    };

    private void NotifyAll()
    {
        RaisePropertyChanged(nameof(Status));
        RaisePropertyChanged(nameof(StatusText));
        RaisePropertyChanged(nameof(StatusMessage));
        RaisePropertyChanged(nameof(Progress));
        RaisePropertyChanged(nameof(RunId));
        RaisePropertyChanged(nameof(IsRunning));
        RaisePropertyChanged(nameof(IsPaused));
        RaisePropertyChanged(nameof(CanRun));
        RaisePropertyChanged(nameof(CanPause));
        RaisePropertyChanged(nameof(CanResume));
        RaisePropertyChanged(nameof(CanStop));
        RaisePropertyChanged(nameof(HasResumableRun));
        RaisePropertyChanged(nameof(LastSummary));
        RaisePropertyChanged(nameof(LastRunText));
        RaiseStateChanged();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private void OnUi(Action action)
    {
        try
        {
            if (_dispatcher.CheckAccess())
            {
                action();
            }
            else if (!_dispatcher.HasShutdownStarted)
            {
                _dispatcher.BeginInvoke(action);
            }
        }
        catch
        {
            // 关闭窗口时忽略调度异常。
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _engine.RunStatusChanged -= OnEngineRunStatusChanged;
        _engine.NodeStateChanged -= OnEngineNodeStateChanged;
        _engine.NodeProgressChanged -= OnEngineNodeProgressChanged;
        _engine.RunProgressChanged -= OnEngineRunProgressChanged;
        _engine.RunCompleted -= OnEngineRunCompleted;

        _pumpTimer.Stop();
        ClearPending();
        _previewPipeline.Dispose();
    }
}
