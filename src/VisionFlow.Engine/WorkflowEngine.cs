using System.Collections.Concurrent;
using System.Reflection;
using log4net;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Diagnostics;
using VisionFlow.Core.Models;
using VisionFlow.Core.Runtime;
using VisionFlow.Engine.Runtime;
using VisionFlow.Engine.WorkflowCore;

namespace VisionFlow.Engine;

/// <summary>
/// 工作流引擎门面：负责一次运行的生命周期、暂停/停止、插件节点执行、检查点续跑与事件上报。
/// DAG 层调度由 DagRunScheduler 完成，单节点执行交由 Workflow Core Step 执行。
/// </summary>
public sealed class WorkflowEngine : IExecutionObserver, IAsyncDisposable
{
    private readonly IAlgorithmRegistry _registry;
    private readonly ICheckpointStore? _checkpointStore;
    private readonly IRunArtifactStore? _artifactStore;
    private readonly IRunHistoryRepository? _runHistory;
    private readonly DagRunScheduler _scheduler;
    private readonly WorkflowCoreNodeInvoker _invoker = new();
    private readonly PauseController _pause = new();
    private readonly ILog _log = LogManager.GetLogger(
        Assembly.GetEntryAssembly() ?? typeof(WorkflowEngine).Assembly,
        "VisionFlow.Engine");
    private readonly object _stateLock = new();

    private CancellationTokenSource? _runCts;
    private IReadOnlyDictionary<string, object?> _lastSharedState =
        new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    private RunStatus _status = RunStatus.Idle;
    private string? _currentRunId;
    private double _lastProgress;

    public WorkflowEngine(
        IAlgorithmRegistry registry,
        ICheckpointStore? checkpointStore = null,
        IRunArtifactStore? artifactStore = null,
        IRunHistoryRepository? runHistory = null,
        IIntermediateResultCache? intermediateResults = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _checkpointStore = checkpointStore;
        _artifactStore = artifactStore;
        _runHistory = runHistory;
        _scheduler = new DagRunScheduler(intermediateResults);

        _pause.PauseStateChanged += OnPauseStateChanged;
    }

    public event EventHandler<RunStatusChangedEventArgs>? RunStatusChanged;

    public event EventHandler<NodeStateChangedEventArgs>? NodeStateChanged;

    public event EventHandler<NodeProgressEventArgs>? NodeProgressChanged;

    public event EventHandler<RunProgressEventArgs>? RunProgressChanged;

    public event EventHandler<RunCompletedEventArgs>? RunCompleted;

    public event EventHandler<EngineLogEventArgs>? LogMessage;

    /// <summary>运行记录成功写入历史库后触发，供历史/仪表盘面板刷新。</summary>
    public event EventHandler<RunSummary>? RunHistorySaved;

    public RunStatus Status
    {
        get { lock (_stateLock) return _status; }
    }

    public string? CurrentRunId
    {
        get { lock (_stateLock) return _currentRunId; }
    }

    /// <summary>最近一次运行结束时的共享状态副本（含变量 “var:xxx”），供单步调试续接。</summary>
    public IReadOnlyDictionary<string, object?> LastSharedState => _lastSharedState;

    public bool IsRunning => Status is RunStatus.Running or RunStatus.Paused;

    public bool IsPaused => _pause.IsPaused;

    public PauseController PauseController => _pause;

    public Task<RunSummary> RunAsync(
        WorkflowDefinition workflow,
        RunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        options ??= new RunOptions();

        if (IsRunning)
        {
            throw new InvalidOperationException("已有流程正在运行，请先停止或等待完成。");
        }

        options.RunId ??= Guid.NewGuid().ToString("N");
        var runId = options.RunId!;

        lock (_stateLock)
        {
            _currentRunId = runId;
            _status = RunStatus.Running;
            _lastProgress = 0;
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        _pause.Reset();
        RaiseStatus(runId, RunStatus.Running, options.ResumeFrom is null ? "运行开始" : "从检查点续跑");
        _log.Info($"{(options.ResumeFrom is null ? "开始运行" : "续跑")}工作流“{workflow.Name}”，RunId={runId}");

        return RunCoreAsync(workflow, options, runId);
    }

    public async Task<RunSummary> ResumeAsync(
        WorkflowDefinition workflow,
        string runId,
        RunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_checkpointStore is null)
        {
            throw new InvalidOperationException("未配置检查点存储，无法续跑。");
        }

        var checkpoint = await _checkpointStore.LoadAsync(runId, cancellationToken).ConfigureAwait(false)
                         ?? throw new InvalidOperationException($"找不到运行 {runId} 的检查点。");

        options ??= new RunOptions();
        options.RunId = runId;
        options.ResumeFrom = checkpoint;

        _log.Info($"从检查点续跑：RunId={runId}，已完成 {checkpoint.CompletedNodeIds.Count} 个节点");
        return await RunAsync(workflow, options, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RunSummary> RunCoreAsync(WorkflowDefinition workflow, RunOptions options, string runId)
    {
        var runCts = _runCts;
        if (runCts is null)
        {
            throw new InvalidOperationException("运行上下文未初始化。");
        }

        PerfTrace.Reset();

        var sharedState = new ConcurrentDictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        sharedState[RunSharedKeys.RunId] = runId;
        sharedState[RunSharedKeys.WorkflowName] = workflow.Name;
        sharedState[RunSharedKeys.StartedAt] = DateTimeOffset.Now;
        sharedState[RunSharedKeys.NodeInputImages] =
            new ConcurrentDictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);

        // 单步调试/单节点运行会把上次的变量与中间结果带入本次运行。
        foreach (var pair in options.InitialSharedValues)
        {
            sharedState[pair.Key] = pair.Value;
        }

        var outputSnapshots = new ConcurrentDictionary<string, NodeOutputSnapshot>(StringComparer.Ordinal);
        foreach (var pair in options.SeedOutputs)
        {
            var seededNode = workflow.FindNode(pair.Key);
            outputSnapshots[pair.Key] = new NodeOutputSnapshot
            {
                NodeId = pair.Key,
                NodeName = seededNode?.Name ?? pair.Key,
                TypeKey = seededNode?.TypeKey ?? string.Empty,
                Outputs = pair.Value
            };
        }

        sharedState[RunSharedKeys.NodeOutputs] = outputSnapshots;

        using var runSpan = PerfTrace.Begin($"运行 {workflow.Name}", "run", runId);

        try
        {
            var summary = await _scheduler.RunAsync(
                workflow,
                options,
                (node, inputs, progress, token) => ExecuteNodeAsync(runId, node, inputs, progress, token, sharedState),
                this,
                _pause,
                _checkpointStore,
                _artifactStore,
                runCts.Token).ConfigureAwait(false);

            if (_runHistory is not null)
            {
                try
                {
                    await _runHistory.SaveAsync(summary, CancellationToken.None).ConfigureAwait(false);
                    RunHistorySaved?.Invoke(this, summary);
                }
                catch (Exception ex)
                {
                    _log.Warn("保存运行历史失败。", ex);
                    RaiseLog(runId, "WARN", $"保存运行历史失败：{ex.Message}");
                }
            }

            lock (_stateLock)
            {
                _status = summary.Status;
            }

            RaiseStatus(runId, summary.Status, summary.Error ?? "运行结束");
            return summary;
        }
        catch (WorkflowValidationException ex)
        {
            lock (_stateLock)
            {
                _status = RunStatus.Failed;
            }

            _log.Error("工作流校验失败。", ex);
            RaiseLog(runId, "ERROR", ex.Message);
            RaiseStatus(runId, RunStatus.Failed, ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                _status = RunStatus.Failed;
            }

            _log.Error("运行发生未处理异常。", ex);
            RaiseLog(runId, "ERROR", ex.Message);
            RaiseStatus(runId, RunStatus.Failed, ex.Message);
            throw;
        }
        finally
        {
            _lastSharedState = new Dictionary<string, object?>(sharedState, StringComparer.OrdinalIgnoreCase);

            lock (_stateLock)
            {
                _runCts?.Dispose();
                _runCts = null;
            }
        }
    }

    private async Task<NodeResult> ExecuteNodeAsync(
        string runId,
        NodeDefinition node,
        IReadOnlyDictionary<string, object?> inputs,
        IProgress<double> progress,
        CancellationToken cancellationToken,
        IDictionary<string, object?> sharedState)
    {
        using var nodeSpan = PerfTrace.Begin($"节点 {node.Name}", "node", runId, node.Id);

        var algorithm = _registry.Create(node.TypeKey);
        if (algorithm is null)
        {
            return NodeResult.Failure(
                $"节点类型未注册：{node.TypeKey}",
                "请确认算法插件已加载，或在节点面板重新拖入该节点。");
        }

        // 属性面板选择的“图像来源”优先于直接连线；记录本节点输入图供下游继续选择。
        inputs = ImageSourceSelection.Apply(node, inputs, sharedState);
        ImageSourceSelection.RecordInputImage(node.Id, inputs, sharedState);

        var context = new NodeExecutionContext
        {
            RunId = runId,
            Node = node,
            Inputs = inputs,
            Parameters = new NodeParameters(node.Parameters),
            Progress = progress,
            CancellationToken = cancellationToken,
            SharedState = sharedState
        };

        NodeResult result;
        using (PerfTrace.Begin($"算法 {node.TypeKey}", "algorithm", runId, node.Id))
        {
            result = await _invoker.InvokeAsync(
                runId,
                node,
                () => algorithm.ExecuteAsync(context),
                cancellationToken).ConfigureAwait(false);
        }

        using (PerfTrace.Begin("结果打包", "pack", runId, node.Id))
        {
            // 视觉类模块统一输出结构化结果：ROI / 中心点 / 角度 / 分数 / 指标装进一个对象。
            if (result.Success)
            {
                var descriptor = _registry.Find(node.TypeKey);
                var resultPort = descriptor?.FindOutput("Result");
                if (resultPort is not null
                    && string.Equals(resultPort.DataType, "VisionResult", StringComparison.OrdinalIgnoreCase)
                    && (!result.Outputs.TryGetValue("Result", out var existing) || existing is null))
                {
                    result.Outputs["Result"] = VisionResultData.Create(node, result);
                }
            }

            // 把成功节点的输出登记到共享状态，后续模块（如存 Excel）可以按“节点名.端口”绑定。
            if (result.Success
                && sharedState.TryGetValue(RunSharedKeys.NodeOutputs, out var snapshot)
                && snapshot is ConcurrentDictionary<string, NodeOutputSnapshot> outputs)
            {
                outputs[node.Id] = new NodeOutputSnapshot
                {
                    NodeId = node.Id,
                    NodeName = node.Name,
                    TypeKey = node.TypeKey,
                    Outputs = new Dictionary<string, object?>(result.Outputs, StringComparer.OrdinalIgnoreCase),
                    DurationMs = result.DurationMs
                };
            }
        }

        return result;
    }

    public void Pause()
    {
        if (Status != RunStatus.Running) return;
        _pause.Pause();
        _log.Info("运行已暂停。");
    }

    public void Resume()
    {
        if (Status != RunStatus.Paused) return;
        _pause.Resume();
        _log.Info("运行已继续。");
    }

    public void Stop()
    {
        var cts = _runCts;
        if (cts is null || cts.IsCancellationRequested) return;

        _log.Warn("请求停止运行。");
        RaiseLog(CurrentRunId ?? string.Empty, "WARN", "收到停止请求");
        cts.Cancel();
    }

    private void OnPauseStateChanged(object? sender, bool paused)
    {
        lock (_stateLock)
        {
            if (_status is not (RunStatus.Running or RunStatus.Paused))
            {
                return;
            }

            _status = paused ? RunStatus.Paused : RunStatus.Running;
        }

        RaiseStatus(CurrentRunId ?? string.Empty, paused ? RunStatus.Paused : RunStatus.Running,
            paused ? "已暂停" : "已继续");
    }

    private void RaiseStatus(string runId, RunStatus status, string? message)
        => RunStatusChanged?.Invoke(this, new RunStatusChangedEventArgs
        {
            RunId = runId,
            Status = status,
            Message = message
        });

    private void RaiseLog(string runId, string level, string message)
        => LogMessage?.Invoke(this, new EngineLogEventArgs
        {
            RunId = runId,
            Level = level,
            Message = message,
            Time = DateTimeOffset.Now
        });

    public void OnRunStarted(RunContext context)
    {
        lock (_stateLock)
        {
            _status = RunStatus.Running;
            _lastProgress = 0;
        }

        RaiseStatus(context.RunId, RunStatus.Running, context.IsResume ? "从检查点续跑" : "运行开始");
        WriteLog("INFO", $"运行开始：{context.Workflow.Name}（{context.Workflow.Id}）");
    }

    public void OnRunProgress(RunContext context, double progress, string message)
    {
        _lastProgress = progress;
        RunProgressChanged?.Invoke(this, new RunProgressEventArgs
        {
            RunId = context.RunId,
            Progress = progress,
            Message = message
        });
    }

    public void OnNodeStateChanged(RunContext context, NodeExecutionState state)
    {
        NodeStateChanged?.Invoke(this, new NodeStateChangedEventArgs
        {
            RunId = context.RunId,
            State = state
        });

        if (state.Status == NodeRunStatus.Failed)
        {
            _log.Warn($"节点失败：{state.NodeName} - {state.Error}");
        }
    }

    public void OnNodeProgress(RunContext context, string nodeId, double progress, string? message)
    {
        NodeProgressChanged?.Invoke(this, new NodeProgressEventArgs
        {
            RunId = context.RunId,
            NodeId = nodeId,
            Progress = progress,
            Message = message
        });
    }

    public void OnLog(RunContext context, string level, string message)
    {
        WriteLog(level, message);
        RaiseLog(context.RunId, level, message);
    }

    public void OnRunCompleted(RunContext context, RunSummary summary)
    {
        lock (_stateLock)
        {
            _status = summary.Status;
        }

        _log.Info($"运行结束：{summary.Status}，耗时 {summary.DurationMs:0} ms，成功 {summary.SucceededCount}，失败 {summary.FailedCount}，跳过 {summary.SkippedCount}");
        RunCompleted?.Invoke(this, new RunCompletedEventArgs { Summary = summary });
        RaiseStatus(context.RunId, summary.Status, summary.Error ?? "运行结束");
        RaiseLog(context.RunId, summary.Status == RunStatus.Completed ? "INFO" : "WARN",
            $"运行结束：{summary.Status}，耗时 {summary.DurationMs:0} ms");
    }

    private void WriteLog(string level, string message)
    {
        switch (level.ToUpperInvariant())
        {
            case "ERROR":
                _log.Error(message);
                break;
            case "WARN":
            case "WARNING":
                _log.Warn(message);
                break;
            case "DEBUG":
                _log.Debug(message);
                break;
            default:
                _log.Info(message);
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        _pause.PauseStateChanged -= OnPauseStateChanged;
        await _invoker.DisposeAsync().ConfigureAwait(false);
    }
}
