using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Graphs;
using VisionFlow.Core.Models;

namespace VisionFlow.Core.Runtime;

public delegate Task<NodeResult> DagNodeExecutor(
    NodeDefinition node,
    IReadOnlyDictionary<string, object?> inputs,
    IProgress<double> progress,
    CancellationToken cancellationToken);

/// <summary>
/// DAG 执行调度器：
/// 1. 校验 DAG 并做拓扑分层；
/// 2. 按层推进，层内无依赖节点默认串行，可切换并行；
/// 3. 每个节点执行“取输入 → 执行算法 → 产出输出”，并实时汇报进度/预览；
/// 4. 支持断点暂停、失败阻断、检查点持久化与续跑；
/// 5. 支持条件分支（未激活端口的下游自动跳过）、计数循环（logic.loop / logic.loopend）
///    以及只运行指定节点/子图。
/// </summary>
public sealed class DagRunScheduler
{
    private const string LoopStartTypeKey = "logic.loop";
    private const string LoopEndTypeKey = "logic.loopend";
    private const string LoopInputTypeKey = "logic.loopinput";
    private const string LoopOutputTypeKey = "logic.loopoutput";

    /// <summary>层内并行度的硬上限，避免用户把并行度调到极端值后压垮工控机。</summary>
    public const int MaxParallelism = 64;

    private readonly IIntermediateResultCache _results;
    private readonly ConcurrentDictionary<string, NodeRunSummary> _summaries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _completed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _blocked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inactiveEdges = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _handledByLoop = new(StringComparer.Ordinal);
    private readonly HashSet<string> _subset = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _checkpointGate = new(1, 1);
    private readonly object _errorLock = new();

    private string _runId = string.Empty;
    private int _finishedCount;
    private int _totalCount;
    private int _stopRequested;
    private int _hasFailure;
    private bool _hasSubset;
    private string? _runError;

    public DagRunScheduler(IIntermediateResultCache? results = null)
    {
        _results = results ?? new InMemoryIntermediateResultCache();
    }

    public async Task<RunSummary> RunAsync(
        WorkflowDefinition workflow,
        RunOptions options,
        DagNodeExecutor executor,
        IExecutionObserver observer,
        PauseController pauseController,
        ICheckpointStore? checkpointStore = null,
        IRunArtifactStore? artifactStore = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(observer);
        ArgumentNullException.ThrowIfNull(pauseController);

        var analysis = DagAnalyzer.Analyze(workflow);
        if (!analysis.IsValid)
        {
            throw new WorkflowValidationException(analysis.Errors);
        }

        ResetState();

        _hasSubset = options.TargetNodeIds is { Count: > 0 };
        if (_hasSubset)
        {
            foreach (var id in ResolveSubset(workflow, options))
            {
                _subset.Add(id);
            }

            if (_subset.Count == 0)
            {
                throw new WorkflowValidationException(new[] { "没有找到要运行的节点。" });
            }
        }

        _totalCount = _hasSubset ? _subset.Count : workflow.Nodes.Count;

        var runId = !string.IsNullOrWhiteSpace(options.ResumeFrom?.RunId)
            ? options.ResumeFrom!.RunId
            : string.IsNullOrWhiteSpace(options.RunId) ? Guid.NewGuid().ToString("N") : options.RunId;

        _runId = runId;
        _results.RemoveRun(runId);

        SeedCachedOutputs(options);
        MarkPrecompleted(options);

        var startedAt = DateTimeOffset.Now;
        var context = new RunContext
        {
            RunId = runId,
            Workflow = workflow,
            IsResume = options.ResumeFrom is not null,
            StartedAt = startedAt
        };

        var runStatus = RunStatus.Running;
        string? runError = null;

        Notify(() => observer.OnRunStarted(context));

        if (options.ResumeFrom is not null)
        {
            await RestoreCheckpointAsync(options.ResumeFrom, options, artifactStore, observer, context, cancellationToken)
                .ConfigureAwait(false);
        }

        Notify(() => observer.OnRunProgress(context, OverallProgress, $"可执行节点 {_totalCount} 个"));

        var loops = PlanLoops(workflow, options.IgnoredLoopStartIds);

        try
        {
            foreach (var level in analysis.Levels)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (options.ExecuteIndependentNodesInParallel && level.Count > 1)
                {
                    using var throttler = new SemaphoreSlim(Math.Clamp(options.MaxDegreeOfParallelism, 1, MaxParallelism));
                    var tasks = level.Select(async node =>
                    {
                        await throttler.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            await ExecuteNodeOrLoopAsync(node, workflow, options, executor, observer, pauseController, checkpointStore, artifactStore, context, loops, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            throttler.Release();
                        }
                    });

                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                else
                {
                    foreach (var node in level)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await ExecuteNodeOrLoopAsync(node, workflow, options, executor, observer, pauseController, checkpointStore, artifactStore, context, loops, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }

            runStatus = Volatile.Read(ref _hasFailure) != 0 ? RunStatus.Failed : RunStatus.Completed;
            lock (_errorLock)
            {
                runError = _runError;
            }
        }
        catch (OperationCanceledException)
        {
            runStatus = RunStatus.Cancelled;
            runError ??= "运行已取消";
            Notify(() => observer.OnLog(context, "WARN", "运行已取消"));
        }
        catch (Exception ex)
        {
            runStatus = RunStatus.Failed;
            runError = ex.Message;
            Notify(() => observer.OnLog(context, "ERROR", $"运行异常：{ex}"));
        }

        var finishedAt = DateTimeOffset.Now;
        var summary = BuildSummary(workflow, runId, startedAt, finishedAt, runStatus, runError, cancellationToken);

        if (runStatus == RunStatus.Cancelled)
        {
            MarkPendingAsCancelled(workflow, observer, context);
        }

        try
        {
            if (options.PersistCheckpoint && checkpointStore is not null)
            {
                await WriteCheckpointAsync(workflow, runId, startedAt, runStatus, context, checkpointStore, artifactStore, options, null, null, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Notify(() => observer.OnLog(context, "ERROR", $"保存运行检查点失败：{ex.Message}"));
        }

        Notify(() => observer.OnRunProgress(context, 1d, runStatus == RunStatus.Completed ? "运行完成" : "运行结束"));
        Notify(() => observer.OnRunCompleted(context, summary));

        return summary;
    }

    private async Task ExecuteNodeOrLoopAsync(
        NodeDefinition node,
        WorkflowDefinition workflow,
        RunOptions options,
        DagNodeExecutor executor,
        IExecutionObserver observer,
        PauseController pauseController,
        ICheckpointStore? checkpointStore,
        IRunArtifactStore? artifactStore,
        RunContext context,
        IReadOnlyDictionary<string, LoopPlan> loops,
        CancellationToken cancellationToken)
    {
        if (_hasSubset && !_subset.Contains(node.Id))
        {
            return;
        }

        if (_handledByLoop.ContainsKey(node.Id))
        {
            return;
        }

        // 新版“循环 / 子流程”节点：节点自身内置子工作流，双击即可编辑，不需要再配对“循环结束”。
        // Mode=子流程 时整体执行一次，否则按循环次数重复执行。
        if (IsType(node, LoopStartTypeKey) && node.SubWorkflow is { Nodes.Count: > 0 })
        {
            if (IsSubflowMode(node))
            {
                await ExecuteSubflowAsync(node, workflow, options, executor, observer, pauseController, checkpointStore, artifactStore, context, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await ExecuteEmbeddedLoopAsync(node, workflow, options, executor, observer, pauseController, checkpointStore, artifactStore, context, cancellationToken)
                    .ConfigureAwait(false);
            }

            return;
        }

        // 组合模块/子流程：内置子工作流整体执行一次，不参与循环规划。
        if (!IsType(node, LoopStartTypeKey) && node.SubWorkflow is { Nodes.Count: > 0 })
        {
            await ExecuteSubflowAsync(node, workflow, options, executor, observer, pauseController, checkpointStore, artifactStore, context, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (loops.TryGetValue(node.Id, out var loop) && IsLoopFullySelected(loop))
        {
            await ExecuteLoopAsync(loop, workflow, options, executor, observer, pauseController, checkpointStore, artifactStore, context, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await ExecuteNodeAsync(node, workflow, options, executor, observer, pauseController, checkpointStore, artifactStore, context, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ExecuteNodeAsync(
        NodeDefinition node,
        WorkflowDefinition workflow,
        RunOptions options,
        DagNodeExecutor executor,
        IExecutionObserver observer,
        PauseController pauseController,
        ICheckpointStore? checkpointStore,
        IRunArtifactStore? artifactStore,
        RunContext context,
        CancellationToken cancellationToken)
    {
        if (_completed.ContainsKey(node.Id))
        {
            return;
        }

        if (Volatile.Read(ref _stopRequested) != 0 && options.FailFast)
        {
            await MarkSkippedAsync(node, workflow, "前序节点失败，运行已终止", observer, context, checkpointStore, artifactStore, options)
                .ConfigureAwait(false);
            return;
        }

        if (!node.IsEnabled)
        {
            _blocked[node.Id] = 0;
            await MarkSkippedAsync(node, workflow, "节点已禁用", observer, context, checkpointStore, artifactStore, options)
                .ConfigureAwait(false);
            return;
        }

        var blockReason = GetBlockReason(workflow, node.Id);
        if (blockReason is not null)
        {
            _blocked[node.Id] = 0;
            await MarkSkippedAsync(node, workflow, blockReason, observer, context, checkpointStore, artifactStore, options)
                .ConfigureAwait(false);
            return;
        }

        if (node.IsBreakpoint && options.HonorBreakpoints)
        {
            pauseController.PauseAtBreakpoint(node.Id, node.Name);
            Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Paused, 0, "命中断点，等待继续", null, 0)));
            Notify(() => observer.OnLog(context, "INFO", $"命中断点：{node.Name}"));
        }

        await pauseController.WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var inputs = CollectInputs(workflow, node.Id);
        var inputPreview = inputs.Values.OfType<IImagePayload>().FirstOrDefault();

        Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Running, 0, "执行中", null, 0, inputPreview: inputPreview)));
        Notify(() => observer.OnLog(context, "DEBUG", $"开始执行节点：{node.Name} ({node.TypeKey})"));

        var progress = new Progress<double>(value =>
        {
            Notify(() => observer.OnNodeProgress(context, node.Id, value, null));
        });

        var stopwatch = Stopwatch.StartNew();
        NodeResult result;

        try
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (options.NodeTimeout > TimeSpan.Zero)
            {
                timeoutSource.CancelAfter(options.NodeTimeout);
            }

            result = await executor(node, inputs, progress, timeoutSource.Token).ConfigureAwait(false)
                     ?? NodeResult.Failure("算法节点未返回结果");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            result = NodeResult.Failure($"节点执行超时（{options.NodeTimeout.TotalSeconds:0.#} 秒）");
        }
        catch (Exception ex)
        {
            result = NodeResult.Failure(ex.Message, ex.ToString());
        }

        stopwatch.Stop();
        result.DurationMs = (long)stopwatch.Elapsed.TotalMilliseconds;

        if (result.Success)
        {
            _results.Set(_runId, node.Id, result.Outputs);
            _completed[node.Id] = 0;

            foreach (var port in result.InactivePorts)
            {
                _inactiveEdges.TryAdd(EdgeKey(node.Id, port), 0);
            }

            var preview = result.Preview ?? result.Outputs.Values.OfType<IImagePayload>().FirstOrDefault();
            var summary = new NodeRunSummary
            {
                NodeId = node.Id,
                NodeName = node.Name,
                TypeKey = node.TypeKey,
                Status = NodeRunStatus.Succeeded,
                DurationMs = result.DurationMs,
                Metrics = new Dictionary<string, double>(result.Metrics, StringComparer.OrdinalIgnoreCase),
                Outputs = new Dictionary<string, object?>(result.Outputs, StringComparer.OrdinalIgnoreCase),
                Preview = preview
            };

            _summaries[node.Id] = summary;
            Interlocked.Increment(ref _finishedCount);

            Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Succeeded, 1, "完成", null, result.DurationMs, preview, result.Metrics, inputPreview, result.Outputs)));
            Notify(() => observer.OnLog(context, "INFO", $"节点完成：{node.Name}，耗时 {result.DurationMs} ms"));
            NotifyProgress(observer, context);
            await PersistAfterNodeAsync(workflow, options, checkpointStore, artifactStore, context, node.Id, null, context.StartedAt)
                .ConfigureAwait(false);
        }
        else
        {
            _blocked[node.Id] = 0;
            Interlocked.Exchange(ref _hasFailure, 1);
            SetRunError($"{node.Name}：{result.Error}");
            if (options.FailFast)
            {
                Interlocked.Exchange(ref _stopRequested, 1);
            }

            var summary = new NodeRunSummary
            {
                NodeId = node.Id,
                NodeName = node.Name,
                TypeKey = node.TypeKey,
                Status = NodeRunStatus.Failed,
                DurationMs = result.DurationMs,
                Error = result.Error,
                Metrics = new Dictionary<string, double>(result.Metrics, StringComparer.OrdinalIgnoreCase),
                Outputs = new Dictionary<string, object?>(result.Outputs, StringComparer.OrdinalIgnoreCase)
            };

            _summaries[node.Id] = summary;
            Interlocked.Increment(ref _finishedCount);

            Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Failed, 1, result.Error ?? "执行失败", result.Error, result.DurationMs, null, null, inputPreview, result.Outputs)));
            Notify(() => observer.OnLog(context, "ERROR", $"节点失败：{node.Name} - {result.Error}"));
            NotifyProgress(observer, context);
            await PersistAfterNodeAsync(workflow, options, checkpointStore, artifactStore, context, null, node.Id, context.StartedAt)
                .ConfigureAwait(false);

            if (options.FailFast)
            {
                Notify(() => observer.OnLog(context, "WARN", "已启用失败即停，后续节点将被跳过"));
            }
        }
    }

    /// <summary>
    /// 执行组合模块/子流程：内置子工作流整体执行一次，
    /// “循环输入”节点注入主流程数据，“循环输出”节点把结果回传。
    /// </summary>
    private async Task ExecuteSubflowAsync(
        NodeDefinition node,
        WorkflowDefinition workflow,
        RunOptions options,
        DagNodeExecutor executor,
        IExecutionObserver observer,
        PauseController pauseController,
        ICheckpointStore? checkpointStore,
        IRunArtifactStore? artifactStore,
        RunContext context,
        CancellationToken cancellationToken)
    {
        var subDefinition = node.SubWorkflow!;
        var subflowInputs = CollectInputs(workflow, node.Id);
        var inputPreview = subflowInputs.Values.OfType<IImagePayload>().FirstOrDefault();

        Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Running, 0, "子流程执行中", null, 0, inputPreview: inputPreview)));
        Notify(() => observer.OnLog(context, "DEBUG", $"开始子流程：{node.Name}"));

        var stopwatch = Stopwatch.StartNew();
        var subWorkflow = subDefinition.Clone();
        var seeds = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
        var precompleted = new List<string>();

        foreach (var subNode in subWorkflow.Nodes.Where(n => IsType(n, LoopInputTypeKey)))
        {
            seeds[subNode.Id] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = subflowInputs.GetValueOrDefault("Image"),
                ["Data"] = subflowInputs.GetValueOrDefault("Data"),
                ["Index"] = 0d,
                ["Total"] = 1d
            };
            precompleted.Add(subNode.Id);
        }

        var subOptions = new RunOptions
        {
            RunId = $"{_runId}-subflow",
            ExecuteIndependentNodesInParallel = false,
            MaxDegreeOfParallelism = 1,
            FailFast = options.FailFast,
            HonorBreakpoints = false,
            PersistCheckpoint = false,
            NodeTimeout = options.NodeTimeout,
            SeedOutputs = seeds,
            PrecompletedNodeIds = precompleted
        };

        var subScheduler = new DagRunScheduler();
        var subSummary = await subScheduler.RunAsync(
                subWorkflow,
                subOptions,
                executor,
                new LoopObserver(observer),
                pauseController,
                null,
                null,
                cancellationToken)
            .ConfigureAwait(false);

        stopwatch.Stop();

        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var preview = inputPreview;

        var subflowOutput = subSummary.Nodes.LastOrDefault(n =>
            string.Equals(n.TypeKey, LoopOutputTypeKey, StringComparison.OrdinalIgnoreCase) && n.Outputs.Count > 0);

        if (subflowOutput is not null)
        {
            outputs = new Dictionary<string, object?>(subflowOutput.Outputs, StringComparer.OrdinalIgnoreCase);
            if ((subflowOutput.Preview as IImagePayload ?? outputs.Values.OfType<IImagePayload>().FirstOrDefault()) is { } outputPreview)
            {
                preview = outputPreview;
            }
        }
        else if (subSummary.FinalPreview as IImagePayload is { } finalPreview)
        {
            preview = finalPreview;
        }

        outputs.TryAdd("Image", subflowInputs.GetValueOrDefault("Image"));
        outputs.TryAdd("Data", subflowInputs.GetValueOrDefault("Data"));
        if (preview is not null)
        {
            outputs["Image"] = preview;
        }

        outputs["Status"] = subSummary.Status.ToString();
        outputs["DurationMs"] = (double)stopwatch.Elapsed.TotalMilliseconds;

        _results.Set(_runId, node.Id, outputs);
        Interlocked.Increment(ref _finishedCount);

        if (subSummary.Status == RunStatus.Completed)
        {
            _completed[node.Id] = 0;
            _summaries[node.Id] = new NodeRunSummary
            {
                NodeId = node.Id,
                NodeName = node.Name,
                TypeKey = node.TypeKey,
                Status = NodeRunStatus.Succeeded,
                DurationMs = (long)stopwatch.Elapsed.TotalMilliseconds,
                Outputs = new Dictionary<string, object?>(outputs, StringComparer.OrdinalIgnoreCase),
                Preview = preview,
                Metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Nodes"] = subSummary.Nodes.Count,
                    ["DurationMs"] = stopwatch.Elapsed.TotalMilliseconds
                }
            };

            Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Succeeded, 1, $"完成 {subSummary.Nodes.Count} 个节点", null, stopwatch.Elapsed.TotalMilliseconds, preview, inputPreview: inputPreview)));
            Notify(() => observer.OnLog(context, "INFO", $"子流程完成：{node.Name}，耗时 {stopwatch.Elapsed.TotalMilliseconds:0} ms"));
        }
        else
        {
            if (subSummary.Status == RunStatus.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            var error = subSummary.Error ?? "子流程执行失败";
            _blocked[node.Id] = 0;
            Interlocked.Exchange(ref _hasFailure, 1);
            SetRunError($"{node.Name}：{error}");
            if (options.FailFast)
            {
                Interlocked.Exchange(ref _stopRequested, 1);
            }

            _summaries[node.Id] = new NodeRunSummary
            {
                NodeId = node.Id,
                NodeName = node.Name,
                TypeKey = node.TypeKey,
                Status = NodeRunStatus.Failed,
                DurationMs = (long)stopwatch.Elapsed.TotalMilliseconds,
                Error = error,
                Outputs = new Dictionary<string, object?>(outputs, StringComparer.OrdinalIgnoreCase),
                Preview = preview
            };

            Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Failed, 1, error, error, stopwatch.Elapsed.TotalMilliseconds, preview, inputPreview: inputPreview)));
            Notify(() => observer.OnLog(context, "ERROR", $"子流程失败：{node.Name} - {error}"));
        }

        NotifyProgress(observer, context);
        await PersistAfterNodeAsync(workflow, options, checkpointStore, artifactStore, context,
                subSummary.Status == RunStatus.Completed ? node.Id : null,
                subSummary.Status == RunStatus.Completed ? null : node.Id,
                context.StartedAt)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 执行内置子工作流的循环节点：子工作流整体重复 Count 次，
    /// “循环输入”节点注入主流程数据与轮次，“循环输出”节点回传最后一轮结果。
    /// </summary>
    private async Task ExecuteEmbeddedLoopAsync(
        NodeDefinition node,
        WorkflowDefinition workflow,
        RunOptions options,
        DagNodeExecutor executor,
        IExecutionObserver observer,
        PauseController pauseController,
        ICheckpointStore? checkpointStore,
        IRunArtifactStore? artifactStore,
        RunContext context,
        CancellationToken cancellationToken)
    {
        var count = ParseLoopCount(node);
        var subDefinition = node.SubWorkflow!;
        var loopInputs = CollectInputs(workflow, node.Id);
        var inputPreview = loopInputs.Values.OfType<IImagePayload>().FirstOrDefault();

        Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Running, 0, $"循环 0/{count}", null, 0, inputPreview: inputPreview)));
        Notify(() => observer.OnLog(context, "DEBUG", $"开始循环节点：{node.Name}（{count} 轮）"));

        var stopwatch = Stopwatch.StartNew();
        var lastOutputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var lastPreview = inputPreview;
        var completedIterations = 0;
        string? error = null;

        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var subWorkflow = subDefinition.Clone();
            var seeds = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
            var precompleted = new List<string>();

            foreach (var subNode in subWorkflow.Nodes.Where(n => IsType(n, LoopInputTypeKey)))
            {
                seeds[subNode.Id] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Image"] = loopInputs.GetValueOrDefault("Image"),
                    ["Data"] = loopInputs.GetValueOrDefault("Data"),
                    ["Index"] = (double)index,
                    ["Total"] = (double)count
                };
                precompleted.Add(subNode.Id);
            }

            var subOptions = new RunOptions
            {
                RunId = $"{_runId}-loop{index}",
                ExecuteIndependentNodesInParallel = false,
                MaxDegreeOfParallelism = 1,
                FailFast = options.FailFast,
                HonorBreakpoints = false,
                PersistCheckpoint = false,
                NodeTimeout = options.NodeTimeout,
                SeedOutputs = seeds,
                PrecompletedNodeIds = precompleted
            };

            var subScheduler = new DagRunScheduler();
            var subSummary = await subScheduler.RunAsync(
                    subWorkflow,
                    subOptions,
                    executor,
                    new LoopObserver(observer),
                    pauseController,
                    null,
                    null,
                    cancellationToken)
                .ConfigureAwait(false);

            completedIterations = index + 1;

            var loopOutput = subSummary.Nodes.LastOrDefault(n =>
                string.Equals(n.TypeKey, LoopOutputTypeKey, StringComparison.OrdinalIgnoreCase) && n.Outputs.Count > 0);

            if (loopOutput is not null)
            {
                lastOutputs = new Dictionary<string, object?>(loopOutput.Outputs, StringComparer.OrdinalIgnoreCase);
                var preview = loopOutput.Preview as IImagePayload ?? lastOutputs.Values.OfType<IImagePayload>().FirstOrDefault();
                if (preview is not null)
                {
                    lastPreview = preview;
                }
            }
            else if (subSummary.FinalPreview as IImagePayload is { } finalPreview)
            {
                lastPreview = finalPreview;
            }

            if (subSummary.Status != RunStatus.Completed)
            {
                error = subSummary.Error ?? $"循环第 {index + 1} 轮失败";
                Interlocked.Exchange(ref _hasFailure, 1);
                SetRunError($"{node.Name}：{error}");
                Notify(() => observer.OnLog(context, "ERROR", $"循环 {node.Name}：第 {index + 1}/{count} 轮失败 - {error}"));

                if (subSummary.Status == RunStatus.Cancelled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                if (options.FailFast)
                {
                    Interlocked.Exchange(ref _stopRequested, 1);
                    break;
                }
            }

            Notify(() => observer.OnRunProgress(context, OverallProgress, $"循环 {node.Name}：第 {index + 1}/{count} 轮"));
            Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Running, (double)(index + 1) / count, $"循环 {index + 1}/{count}", null, 0, lastPreview, inputPreview: inputPreview)));
        }

        stopwatch.Stop();

        lastOutputs["Index"] = (double)Math.Max(0, completedIterations - 1);
        lastOutputs["Total"] = (double)count;
        lastOutputs["Iterations"] = (double)completedIterations;
        lastOutputs.TryAdd("Image", loopInputs.GetValueOrDefault("Image"));
        lastOutputs.TryAdd("Data", loopInputs.GetValueOrDefault("Data"));

        if (lastPreview is not null)
        {
            lastOutputs["Image"] = lastPreview;
        }

        _results.Set(_runId, node.Id, lastOutputs);
        Interlocked.Increment(ref _finishedCount);

        if (string.IsNullOrWhiteSpace(error))
        {
            _completed[node.Id] = 0;
            _summaries[node.Id] = new NodeRunSummary
            {
                NodeId = node.Id,
                NodeName = node.Name,
                TypeKey = node.TypeKey,
                Status = NodeRunStatus.Succeeded,
                DurationMs = (long)stopwatch.Elapsed.TotalMilliseconds,
                Outputs = new Dictionary<string, object?>(lastOutputs, StringComparer.OrdinalIgnoreCase),
                Preview = lastPreview,
                Metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Iterations"] = completedIterations,
                    ["Total"] = count
                }
            };

            Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Succeeded, 1, $"完成 {completedIterations} 轮", null, stopwatch.Elapsed.TotalMilliseconds, lastPreview, inputPreview: inputPreview)));
            Notify(() => observer.OnLog(context, "INFO", $"循环节点完成：{node.Name}，共 {completedIterations} 轮，耗时 {stopwatch.Elapsed.TotalMilliseconds:0} ms"));
        }
        else
        {
            _blocked[node.Id] = 0;
            _summaries[node.Id] = new NodeRunSummary
            {
                NodeId = node.Id,
                NodeName = node.Name,
                TypeKey = node.TypeKey,
                Status = NodeRunStatus.Failed,
                DurationMs = (long)stopwatch.Elapsed.TotalMilliseconds,
                Error = error,
                Outputs = new Dictionary<string, object?>(lastOutputs, StringComparer.OrdinalIgnoreCase),
                Preview = lastPreview
            };

            Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Failed, 1, error, error, stopwatch.Elapsed.TotalMilliseconds, lastPreview, inputPreview: inputPreview)));
        }

        NotifyProgress(observer, context);
        await PersistAfterNodeAsync(workflow, options, checkpointStore, artifactStore, context,
                string.IsNullOrWhiteSpace(error) ? node.Id : null,
                string.IsNullOrWhiteSpace(error) ? null : node.Id,
                context.StartedAt)
            .ConfigureAwait(false);
    }

    /// <summary>计数循环：起点执行一次，循环体（含 loopend）执行 Count 次。</summary>
    private async Task ExecuteLoopAsync(
        LoopPlan loop,
        WorkflowDefinition workflow,
        RunOptions options,
        DagNodeExecutor executor,
        IExecutionObserver observer,
        PauseController pauseController,
        ICheckpointStore? checkpointStore,
        IRunArtifactStore? artifactStore,
        RunContext context,
        CancellationToken cancellationToken)
    {
        var start = workflow.FindNode(loop.StartId);
        if (start is null)
        {
            return;
        }

        _handledByLoop.TryAdd(loop.StartId, 0);
        foreach (var bodyId in loop.BodyIds)
        {
            _handledByLoop.TryAdd(bodyId, 0);
        }

        var count = ParseLoopCount(start);

        await ExecuteNodeAsync(start, workflow, options, executor, observer, pauseController, checkpointStore, artifactStore, context, cancellationToken)
            .ConfigureAwait(false);

        if (!_completed.ContainsKey(start.Id))
        {
            foreach (var id in loop.BodyIds)
            {
                var bodyNode = workflow.FindNode(id);
                if (bodyNode is null) continue;
                _blocked[id] = 0;
                await MarkSkippedAsync(bodyNode, workflow, "循环起点未成功执行", observer, context, checkpointStore, artifactStore, options)
                    .ConfigureAwait(false);
            }

            return;
        }

        var startOutputs = _results.TryGet(_runId, start.Id, out var outputs)
            ? outputs
            : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        Interlocked.Add(ref _totalCount, loop.BodyIds.Count * Math.Max(0, count - 1));

        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var subWorkflow = BuildLoopWorkflow(workflow, loop, index, count);
            var seeded = new Dictionary<string, object?>(startOutputs, StringComparer.OrdinalIgnoreCase)
            {
                ["Index"] = (double)index,
                ["Total"] = (double)count
            };

            var subOptions = new RunOptions
            {
                RunId = $"{_runId}-loop{index}",
                ExecuteIndependentNodesInParallel = false,
                MaxDegreeOfParallelism = 1,
                FailFast = options.FailFast,
                HonorBreakpoints = false,
                PersistCheckpoint = false,
                NodeTimeout = options.NodeTimeout,
                PrecompletedNodeIds = new List<string> { start.Id },
                IgnoredLoopStartIds = new List<string> { start.Id },
                SeedOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal)
                {
                    [start.Id] = seeded
                }
            };

            var subScheduler = new DagRunScheduler();
            var subSummary = await subScheduler.RunAsync(
                    subWorkflow,
                    subOptions,
                    executor,
                    new LoopObserver(observer),
                    pauseController,
                    null,
                    null,
                    cancellationToken)
                .ConfigureAwait(false);

            MergeLoopSummary(subSummary, loop, start.Id);

            Interlocked.Add(ref _finishedCount, loop.BodyIds.Count);
            Notify(() => observer.OnRunProgress(context, OverallProgress, $"循环 {start.Name}：第 {index + 1}/{count} 轮"));
            Notify(() => observer.OnLog(context, "DEBUG", $"循环 {start.Name}：完成第 {index + 1}/{count} 轮"));

            if (subSummary.Status != RunStatus.Completed)
            {
                Interlocked.Exchange(ref _hasFailure, 1);
                SetRunError(subSummary.Error ?? $"循环 {start.Name} 第 {index + 1} 轮失败");
                if (subSummary.Status == RunStatus.Cancelled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                if (options.FailFast)
                {
                    Interlocked.Exchange(ref _stopRequested, 1);
                    break;
                }
            }
        }

        NotifyProgress(observer, context);
    }

    private void MergeLoopSummary(RunSummary summary, LoopPlan loop, string startNodeId)
    {
        foreach (var node in summary.Nodes)
        {
            if (string.Equals(node.NodeId, startNodeId, StringComparison.Ordinal))
            {
                continue;
            }

            _summaries[node.NodeId] = node;

            if (node.Outputs.Count > 0)
            {
                _results.Set(_runId, node.NodeId, node.Outputs);
            }

            if (node.Status == NodeRunStatus.Succeeded)
            {
                _completed[node.NodeId] = 0;
            }
            else
            {
                _blocked[node.NodeId] = 0;
            }
        }
    }

    private WorkflowDefinition BuildLoopWorkflow(WorkflowDefinition workflow, LoopPlan loop, int index, int total)
    {
        var ids = new HashSet<string>(loop.BodyIds, StringComparer.Ordinal) { loop.StartId };

        var nodes = workflow.Nodes
            .Where(n => ids.Contains(n.Id))
            .Select(n =>
            {
                var clone = CloneNode(n);
                if (string.Equals(n.Id, loop.StartId, StringComparison.Ordinal))
                {
                    clone.Parameters["Index"] = index.ToString(CultureInfo.InvariantCulture);
                    clone.Parameters["Total"] = total.ToString(CultureInfo.InvariantCulture);
                }
                else if (string.Equals(n.Id, loop.EndId, StringComparison.Ordinal))
                {
                    clone.Parameters["Iterations"] = total.ToString(CultureInfo.InvariantCulture);
                }

                return clone;
            })
            .ToList();

        var edges = workflow.Edges
            .Where(e => ids.Contains(e.SourceNodeId) && ids.Contains(e.TargetNodeId))
            .Select(e => new EdgeDefinition
            {
                SourceNodeId = e.SourceNodeId,
                SourcePort = e.SourcePort,
                TargetNodeId = e.TargetNodeId,
                TargetPort = e.TargetPort
            })
            .ToList();

        return new WorkflowDefinition
        {
            Id = workflow.Id,
            Name = workflow.Name,
            Description = workflow.Description,
            Nodes = nodes,
            Edges = edges
        };
    }

    private static NodeDefinition CloneNode(NodeDefinition node)
        => new()
        {
            Id = node.Id,
            TypeKey = node.TypeKey,
            Name = node.Name,
            X = node.X,
            Y = node.Y,
            IsEnabled = node.IsEnabled,
            IsBreakpoint = node.IsBreakpoint,
            Parameters = new Dictionary<string, string>(node.Parameters, StringComparer.OrdinalIgnoreCase),
            SubWorkflow = node.SubWorkflow?.Clone()
        };

    private int ParseLoopCount(NodeDefinition start)
    {
        var text = start.GetParameter("Count", "3");
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
        {
            count = 3;
        }

        return Math.Clamp(count, 1, 100_000);
    }

    private bool IsLoopFullySelected(LoopPlan loop)
        => !_hasSubset || loop.BodyIds.All(_subset.Contains);

    private HashSet<string> ResolveSubset(WorkflowDefinition workflow, RunOptions options)
    {
        var subset = new HashSet<string>(StringComparer.Ordinal);

        foreach (var id in options.TargetNodeIds)
        {
            if (workflow.FindNode(id) is null) continue;
            subset.Add(id);

            if (options.IncludeUpstreamNodes)
            {
                subset.UnionWith(DagAnalyzer.GetUpstreamNodeIds(workflow, id));
            }
        }

        return subset;
    }

    private void SeedCachedOutputs(RunOptions options)
    {
        foreach (var (nodeId, outputs) in options.SeedOutputs)
        {
            if (string.IsNullOrWhiteSpace(nodeId) || outputs is null || outputs.Count == 0)
            {
                continue;
            }

            _results.Set(_runId, nodeId, outputs);
        }
    }

    private void MarkPrecompleted(RunOptions options)
    {
        foreach (var id in options.PrecompletedNodeIds)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                _completed[id] = 0;
            }
        }
    }

    private async Task MarkSkippedAsync(
        NodeDefinition node,
        WorkflowDefinition workflow,
        string reason,
        IExecutionObserver observer,
        RunContext context,
        ICheckpointStore? checkpointStore,
        IRunArtifactStore? artifactStore,
        RunOptions options)
    {
        if (_completed.ContainsKey(node.Id)) return;

        // 禁止对同一节点重复计数：只有第一次进入时写 summary。
        var summary = new NodeRunSummary
        {
            NodeId = node.Id,
            NodeName = node.Name,
            TypeKey = node.TypeKey,
            Status = NodeRunStatus.Skipped,
            Error = reason
        };

        if (!_summaries.TryAdd(node.Id, summary))
        {
            return;
        }

        Interlocked.Increment(ref _finishedCount);
        Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Skipped, 0, reason, reason, 0)));
        Notify(() => observer.OnLog(context, "WARN", $"跳过节点：{node.Name} - {reason}"));
        NotifyProgress(observer, context);

        await PersistAfterNodeAsync(workflow, options, checkpointStore, artifactStore, context, null, null, context.StartedAt)
            .ConfigureAwait(false);
    }

    private async Task PersistAfterNodeAsync(
        WorkflowDefinition workflow,
        RunOptions options,
        ICheckpointStore? checkpointStore,
        IRunArtifactStore? artifactStore,
        RunContext context,
        string? currentCompletedNodeId,
        string? failedNodeId,
        DateTimeOffset startedAt)
    {
        if (!options.PersistCheckpoint || checkpointStore is null)
        {
            return;
        }

        try
        {
            await WriteCheckpointAsync(workflow, context.RunId, startedAt, RunStatus.Running, context, checkpointStore, artifactStore, options, currentCompletedNodeId, failedNodeId)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"保存检查点失败: {ex}");
        }
    }

    private async Task WriteCheckpointAsync(
        WorkflowDefinition workflow,
        string runId,
        DateTimeOffset startedAt,
        RunStatus status,
        RunContext context,
        ICheckpointStore checkpointStore,
        IRunArtifactStore? artifactStore,
        RunOptions options,
        string? currentNodeId,
        string? failedNodeId,
        CancellationToken cancellationToken = default)
    {
        await _checkpointGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var checkpoint = new RunCheckpoint
            {
                RunId = runId,
                WorkflowId = workflow.Id,
                WorkflowName = workflow.Name,
                Status = status,
                StartedAt = startedAt,
                UpdatedAt = DateTimeOffset.Now,
                CurrentNodeId = currentNodeId,
                FailedNodeId = failedNodeId,
                CompletedNodeIds = _completed.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList(),
                Nodes = workflow.Nodes
                    .Where(n => _summaries.ContainsKey(n.Id))
                    .Select(n => _summaries[n.Id])
                    .ToList()
            };

            foreach (var nodeId in _summaries.Keys)
            {
                if (!_results.TryGet(_runId, nodeId, out var portValues))
                {
                    continue;
                }

                var persistedPorts = new Dictionary<string, PersistedValue>(StringComparer.OrdinalIgnoreCase);

                foreach (var (port, value) in portValues)
                {
                    if (value is null) continue;

                    if (artifactStore is not null && artifactStore.CanStore(value))
                    {
                        try
                        {
                            var path = await artifactStore.SaveAsync(runId, nodeId, port, value, cancellationToken).ConfigureAwait(false);
                            persistedPorts[port] = new PersistedValue
                            {
                                Kind = PersistedValueKinds.Artifact,
                                ArtifactPath = path
                            };
                            continue;
                        }
                        catch (Exception ex)
                        {
                            Notify(() => System.Diagnostics.Debug.WriteLine($"保存节点输出图像失败: {nodeId}/{port}: {ex.Message}"));
                        }
                    }

                    var encoded = CheckpointValueCodec.Encode(value);
                    if (encoded is not null)
                    {
                        persistedPorts[port] = encoded;
                    }
                }

                if (persistedPorts.Count > 0)
                {
                    checkpoint.Outputs[nodeId] = persistedPorts;
                }
            }

            await checkpointStore.SaveAsync(checkpoint, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _checkpointGate.Release();
        }
    }

    private async Task RestoreCheckpointAsync(
        RunCheckpoint checkpoint,
        RunOptions options,
        IRunArtifactStore? artifactStore,
        IExecutionObserver observer,
        RunContext context,
        CancellationToken cancellationToken)
    {
        foreach (var completedId in checkpoint.CompletedNodeIds)
        {
            _completed[completedId] = 0;
        }

        foreach (var summary in checkpoint.Nodes)
        {
            _summaries[summary.NodeId] = summary;
        }

        foreach (var (nodeId, ports) in checkpoint.Outputs)
        {
            var bag = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            foreach (var (port, persisted) in ports)
            {
                object? value = null;

                if (persisted.Kind == PersistedValueKinds.Artifact
                    && !string.IsNullOrWhiteSpace(persisted.ArtifactPath)
                    && artifactStore is not null)
                {
                    try
                    {
                        value = await artifactStore.LoadAsync(persisted.ArtifactPath, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Notify(() => observer.OnLog(context, "WARN", $"恢复节点 {nodeId}/{port} 图像失败：{ex.Message}"));
                    }
                }
                else
                {
                    value = CheckpointValueCodec.Decode(persisted);
                }

                if (value is not null)
                {
                    bag[port] = value;
                }
            }

            if (bag.Count > 0)
            {
                _results.Set(checkpoint.RunId, nodeId, bag);

                if (_summaries.TryGetValue(nodeId, out var summary) && summary.Preview is null)
                {
                    summary.Preview = bag.Values.OfType<IImagePayload>().FirstOrDefault();
                }
            }
        }

        _finishedCount = _completed.Count;

        foreach (var summary in checkpoint.Nodes)
        {
            Notify(() => observer.OnNodeStateChanged(context, new NodeExecutionState
            {
                NodeId = summary.NodeId,
                NodeName = summary.NodeName,
                TypeKey = summary.TypeKey,
                Status = summary.Status,
                Progress = summary.Status == NodeRunStatus.Succeeded ? 1 : 0,
                Message = "从检查点恢复",
                Error = summary.Error,
                DurationMs = summary.DurationMs,
                Preview = summary.Preview,
                Metrics = new Dictionary<string, double>(summary.Metrics, StringComparer.OrdinalIgnoreCase),
                Outputs = new Dictionary<string, object?>(summary.Outputs, StringComparer.OrdinalIgnoreCase)
            }));
        }

        Notify(() => observer.OnLog(context, "INFO",
            $"从检查点续跑：已完成 {checkpoint.CompletedNodeIds.Count} 个节点，当前进度 {OverallProgress:P0}"));
    }

    private Dictionary<string, object?> CollectInputs(WorkflowDefinition workflow, string nodeId)
    {
        var inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (var edge in workflow.Edges.Where(e => e.TargetNodeId == nodeId))
        {
            if (_results.TryGet(_runId, edge.SourceNodeId, out var bag) && bag.TryGetValue(edge.SourcePort, out var value))
            {
                inputs[edge.TargetPort] = value;
            }
            else
            {
                inputs.TryAdd(edge.TargetPort, null);
            }
        }

        return inputs;
    }

    /// <summary>
    /// 判断节点是否应因上游原因跳过。仅当“所有输入边都不可用”时才算阻断，
    /// 这样条件分支汇合到同一节点时仍能继续执行。
    /// </summary>
    private string? GetBlockReason(WorkflowDefinition workflow, string nodeId)
    {
        string? reason = null;
        var hasIncoming = false;

        foreach (var edge in workflow.Edges)
        {
            if (!string.Equals(edge.TargetNodeId, nodeId, StringComparison.Ordinal))
            {
                continue;
            }

            hasIncoming = true;

            if (_blocked.ContainsKey(edge.SourceNodeId))
            {
                reason ??= "上游节点失败或跳过";
                continue;
            }

            if (_inactiveEdges.ContainsKey(EdgeKey(edge.SourceNodeId, edge.SourcePort)))
            {
                reason ??= "条件分支未命中";
                continue;
            }

            // 存在一条可用输入边，节点可以执行。
            return null;
        }

        return hasIncoming ? reason ?? "上游节点未执行" : null;
    }

    private static string EdgeKey(string nodeId, string port) => nodeId + "|" + port;

    private static bool IsType(NodeDefinition node, string typeKey)
        => string.Equals(node.TypeKey, typeKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>“循环 / 子流程”节点在 Mode=子流程 时整体执行一次。</summary>
    private static bool IsSubflowMode(NodeDefinition node)
        => node.Parameters.TryGetValue("Mode", out var mode)
           && string.Equals(mode?.Trim(), "子流程", StringComparison.Ordinal);

    private static Dictionary<string, LoopPlan> PlanLoops(
        WorkflowDefinition workflow,
        IReadOnlyCollection<string>? ignoredStartIds = null)
    {
        var result = new Dictionary<string, LoopPlan>(StringComparer.Ordinal);
        var ignored = ignoredStartIds is null
            ? null
            : new HashSet<string>(ignoredStartIds, StringComparer.Ordinal);

        foreach (var start in workflow.Nodes.Where(n => IsType(n, LoopStartTypeKey) && n.SubWorkflow is not { Nodes.Count: > 0 }))
        {
            if (ignored?.Contains(start.Id) == true)
            {
                continue;
            }

            var distances = ComputeDistances(workflow, start.Id);
            var end = workflow.Nodes
                .Where(n => IsType(n, LoopEndTypeKey) && distances.ContainsKey(n.Id))
                .OrderBy(n => distances[n.Id])
                .FirstOrDefault();

            if (end is null)
            {
                continue;
            }

            var canReachEnd = new HashSet<string>(StringComparer.Ordinal) { end.Id };
            var pending = new Stack<string>();
            pending.Push(end.Id);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                foreach (var edge in workflow.Edges.Where(e => string.Equals(e.TargetNodeId, current, StringComparison.Ordinal)))
                {
                    if (canReachEnd.Add(edge.SourceNodeId))
                    {
                        pending.Push(edge.SourceNodeId);
                    }
                }
            }

            var body = canReachEnd
                .Where(id => !string.Equals(id, start.Id, StringComparison.Ordinal) && distances.ContainsKey(id))
                .ToList();

            if (body.Count == 0)
            {
                continue;
            }

            result[start.Id] = new LoopPlan
            {
                StartId = start.Id,
                EndId = end.Id,
                BodyIds = body
            };
        }

        return result;
    }

    private static Dictionary<string, int> ComputeDistances(WorkflowDefinition workflow, string startNodeId)
    {
        var distances = new Dictionary<string, int>(StringComparer.Ordinal);
        var queue = new Queue<(string Id, int Distance)>();
        queue.Enqueue((startNodeId, 0));

        while (queue.Count > 0)
        {
            var (id, distance) = queue.Dequeue();
            if (!distances.TryAdd(id, distance))
            {
                continue;
            }

            foreach (var edge in workflow.Edges.Where(e => string.Equals(e.SourceNodeId, id, StringComparison.Ordinal)))
            {
                if (!distances.ContainsKey(edge.TargetNodeId))
                {
                    queue.Enqueue((edge.TargetNodeId, distance + 1));
                }
            }
        }

        return distances;
    }

    private RunSummary BuildSummary(
        WorkflowDefinition workflow,
        string runId,
        DateTimeOffset startedAt,
        DateTimeOffset finishedAt,
        RunStatus status,
        string? error,
        CancellationToken cancellationToken)
    {
        var sourceNodes = _hasSubset
            ? workflow.Nodes.Where(n => _subset.Contains(n.Id))
            : workflow.Nodes;

        var nodes = sourceNodes
            .Select(node =>
            {
                if (_summaries.TryGetValue(node.Id, out var summary))
                {
                    return summary;
                }

                if (_completed.ContainsKey(node.Id))
                {
                    return new NodeRunSummary
                    {
                        NodeId = node.Id,
                        NodeName = node.Name,
                        TypeKey = node.TypeKey,
                        Status = NodeRunStatus.Succeeded
                    };
                }

                return new NodeRunSummary
                {
                    NodeId = node.Id,
                    NodeName = node.Name,
                    TypeKey = node.TypeKey,
                    Status = cancellationToken.IsCancellationRequested ? NodeRunStatus.Cancelled : NodeRunStatus.Skipped
                };
            })
            .ToList();

        var finalPreview = nodes
            .Where(n => n.Status == NodeRunStatus.Succeeded && n.Preview is not null)
            .Select(n => n.Preview)
            .LastOrDefault();

        return new RunSummary
        {
            RunId = runId,
            WorkflowId = workflow.Id,
            WorkflowName = workflow.Name,
            Status = status,
            StartedAt = startedAt,
            FinishedAt = finishedAt,
            DurationMs = (finishedAt - startedAt).TotalMilliseconds,
            Error = error,
            Nodes = nodes,
            FinalPreview = finalPreview
        };
    }

    private void MarkPendingAsCancelled(WorkflowDefinition workflow, IExecutionObserver observer, RunContext context)
    {
        foreach (var node in workflow.Nodes)
        {
            if (_hasSubset && !_subset.Contains(node.Id))
            {
                continue;
            }

            if (_summaries.ContainsKey(node.Id))
            {
                continue;
            }

            _summaries[node.Id] = new NodeRunSummary
            {
                NodeId = node.Id,
                NodeName = node.Name,
                TypeKey = node.TypeKey,
                Status = NodeRunStatus.Cancelled
            };

            Notify(() => observer.OnNodeStateChanged(context, Snapshot(node, NodeRunStatus.Cancelled, 0, "已取消", null, 0)));
        }
    }

    private void ResetState()
    {
        _summaries.Clear();
        _completed.Clear();
        _blocked.Clear();
        _inactiveEdges.Clear();
        _handledByLoop.Clear();
        _subset.Clear();
        _hasSubset = false;
        _finishedCount = 0;
        _totalCount = 0;
        _stopRequested = 0;
        _hasFailure = 0;
        lock (_errorLock)
        {
            _runError = null;
        }
    }

    private double OverallProgress
    {
        get
        {
            var total = Volatile.Read(ref _totalCount);
            return total <= 0 ? 0 : Math.Clamp((double)Volatile.Read(ref _finishedCount) / total, 0d, 1d);
        }
    }

    private void SetRunError(string message)
    {
        lock (_errorLock)
        {
            _runError ??= message;
        }
    }

    private void NotifyProgress(IExecutionObserver observer, RunContext context)
    {
        var progress = OverallProgress;
        Notify(() => observer.OnRunProgress(context, progress, $"已完成 {_finishedCount}/{_totalCount} 个节点"));
    }

    private static NodeExecutionState Snapshot(
        NodeDefinition node,
        NodeRunStatus status,
        double progress,
        string? message,
        string? error,
        double durationMs,
        object? preview = null,
        Dictionary<string, double>? metrics = null,
        object? inputPreview = null,
        Dictionary<string, object?>? outputs = null)
        => new()
        {
            NodeId = node.Id,
            NodeName = node.Name,
            TypeKey = node.TypeKey,
            Status = status,
            Progress = progress,
            Message = message,
            Error = error,
            DurationMs = durationMs,
            Preview = preview,
            InputPreview = inputPreview,
            Metrics = metrics is null
                ? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(metrics, StringComparer.OrdinalIgnoreCase),
            Outputs = outputs is null
                ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object?>(outputs, StringComparer.OrdinalIgnoreCase),
            IsBreakpoint = node.IsBreakpoint
        };

    private static void Notify(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"执行观察者回调异常: {ex}");
        }
    }

    private sealed class LoopPlan
    {
        public string StartId { get; init; } = string.Empty;

        public string EndId { get; init; } = string.Empty;

        public List<string> BodyIds { get; init; } = new();
    }

    /// <summary>循环内部的子运行不应该向外广播“运行开始/完成”，只转发节点状态。</summary>
    private sealed class LoopObserver : ExecutionObserverBase
    {
        private readonly IExecutionObserver _inner;

        public LoopObserver(IExecutionObserver inner) => _inner = inner;

        public override void OnNodeStateChanged(RunContext context, NodeExecutionState state)
            => _inner.OnNodeStateChanged(context, state);

        public override void OnNodeProgress(RunContext context, string nodeId, double progress, string? message)
            => _inner.OnNodeProgress(context, nodeId, progress, message);

        public override void OnLog(RunContext context, string level, string message)
            => _inner.OnLog(context, level, message);
    }
}
