using System.IO;
using System.Windows;
using log4net;
using Microsoft.Win32;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Graphs;
using VisionFlow.Core.Models;
using VisionFlow.Core.Runtime;
using VisionFlow.Data.Logging;
using VisionFlow.Data.Storage;
using VisionFlow.UI.Views;

namespace VisionFlow.UI.ViewModels;

/// <summary>
/// 编辑器门面：新建/打开/保存流程、触发运行/暂停/停止/续跑，并把状态暴露给工具栏与状态栏。
/// </summary>
public sealed class WorkflowEditorViewModel : BindableBase
{
    private readonly WorkflowDocument _document;
    private readonly WorkflowRuntimeCoordinator _coordinator;
    private readonly JsonWorkflowStore _jsonStore;
    private readonly IWorkflowRepository _workflowRepository;
    private readonly ICheckpointStore _checkpointStore;
    private readonly IEventAggregator _events;
    private readonly ILog _log = Log4NetBootstrapper.GetLogger("VisionFlow.UI.Editor");

    private string _hint = "从左侧工具箱拖入节点，连接端口后点击“运行”。";
    private string? _resumeRunId;
    private bool _parallelMode;
    private bool _honorBreakpoints = true;
    private bool _initialized;
    private List<string> _stepOrder = new();
    private int _stepIndex;
    private bool _isStepDebugging;
    private string _stepDebugText = "未开始单步调试";

    public WorkflowEditorViewModel(
        WorkflowDocument document,
        WorkflowRuntimeCoordinator coordinator,
        JsonWorkflowStore jsonStore,
        IWorkflowRepository workflowRepository,
        ICheckpointStore checkpointStore,
        IEventAggregator eventAggregator)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _jsonStore = jsonStore ?? throw new ArgumentNullException(nameof(jsonStore));
        _workflowRepository = workflowRepository ?? throw new ArgumentNullException(nameof(workflowRepository));
        _checkpointStore = checkpointStore ?? throw new ArgumentNullException(nameof(checkpointStore));
        _events = eventAggregator ?? throw new ArgumentNullException(nameof(eventAggregator));

        NewCommand = new DelegateCommand(NewWorkflow, () => !IsRunning);
        OpenCommand = new DelegateCommand(async () => await OpenWorkflowAsync().ConfigureAwait(true), () => !IsRunning);
        SaveCommand = new DelegateCommand(async () => await SaveAsync().ConfigureAwait(true), () => !IsRunning);
        SaveAsCommand = new DelegateCommand(async () => await SaveAsAsync().ConfigureAwait(true), () => !IsRunning);
        LoadSampleCommand = new DelegateCommand(LoadSample, () => !IsRunning);
        RunCommand = new DelegateCommand(async () => await RunAsync().ConfigureAwait(true), () => CanRun);
        RunSelectedNodeCommand = new DelegateCommand(
            async () => await RunSelectedNodeAsync(includeUpstream: false).ConfigureAwait(true),
            () => CanRunSelectedNode);
        RunToSelectedNodeCommand = new DelegateCommand(
            async () => await RunSelectedNodeAsync(includeUpstream: true).ConfigureAwait(true),
            () => CanRunSelectedNode);
        PauseCommand = new DelegateCommand(_coordinator.Pause, () => _coordinator.CanPause);
        ResumeCommand = new DelegateCommand(_coordinator.Resume, () => _coordinator.CanResume);
        StopCommand = new DelegateCommand(_coordinator.Stop, () => _coordinator.CanStop);
        ResumeCheckpointCommand = new DelegateCommand(
            async () => await ResumeLastRunAsync().ConfigureAwait(true),
            () => HasResumableRun);
        StepDebugCommand = new DelegateCommand(
            async () => await StepDebugAsync().ConfigureAwait(true),
            () => CanStepDebug);
        StopStepDebugCommand = new DelegateCommand(StopStepDebug, () => _isStepDebugging);
        OpenHmiCommand = new DelegateCommand(OpenHmiStudio);

        _document.Changed += (_, _) =>
        {
            RaisePropertyChanged(nameof(DocumentTitle));
            RaisePropertyChanged(nameof(HasWorkflow));
            RaisePropertyChanged(nameof(NodeCountText));
            RaiseCommands();
        };
        _document.ValidationMessage += (_, message) => Hint = message;
        _document.SelectedNodeChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(SelectedNodeName));
            RaiseCommands();
        };
        _coordinator.StateChanged += (_, _) => OnRuntimeStateChanged();
    }

    public WorkflowDocument Document => _document;

    /// <summary>事件聚合器，供操作界面等附加窗口订阅运行时事件。</summary>
    public IEventAggregator EventAggregator => _events;

    public string DocumentTitle => $"{_document.WorkflowName}{(_document.IsDirty ? " *" : string.Empty)}";

    public string WorkflowName
    {
        get => _document.WorkflowName;
        set
        {
            _document.WorkflowName = value;
            RaisePropertyChanged(nameof(DocumentTitle));
        }
    }

    public bool HasWorkflow => _document.Nodes.Count > 0;

    public string NodeCountText => $"{_document.Nodes.Count} 个节点 / {_document.Connections.Count} 条连线";

    public string Hint
    {
        get => _hint;
        private set => SetProperty(ref _hint, value);
    }

    public string StatusText => _coordinator.StatusText;

    public string StatusMessage => _coordinator.StatusMessage;

    public double Progress => _coordinator.Progress;

    public bool IsRunning => _coordinator.IsRunning;

    public bool IsPaused => _coordinator.IsPaused;

    public string? CurrentRunId => _coordinator.RunId;

    public RunSummary? LastSummary => _coordinator.LastSummary;

    public string LastRunText => _coordinator.LastRunText;

    public bool HasResumableRun => !_coordinator.IsRunning
                                   && (_coordinator.HasResumableRun || !string.IsNullOrWhiteSpace(_resumeRunId));

    public bool CanRun => !_coordinator.IsRunning && _document.Nodes.Count > 0;

    public bool CanRunSelectedNode => !_coordinator.IsRunning && _document.SelectedNode is not null;

    public string SelectedNodeName => _document.SelectedNode?.Name ?? string.Empty;

    public bool CanStepDebug => !_coordinator.IsRunning && _document.Nodes.Count > 0;

    public bool IsStepDebugging => _isStepDebugging;

    public string StepDebugText
    {
        get => _stepDebugText;
        private set => SetProperty(ref _stepDebugText, value);
    }

    public bool ParallelMode
    {
        get => _parallelMode;
        set
        {
            if (!SetProperty(ref _parallelMode, value)) return;
            _coordinator.ParallelMode = value;
        }
    }

    public bool HonorBreakpoints
    {
        get => _honorBreakpoints;
        set
        {
            if (!SetProperty(ref _honorBreakpoints, value)) return;
            _coordinator.HonorBreakpoints = value;
        }
    }

    public DelegateCommand NewCommand { get; }

    public DelegateCommand OpenCommand { get; }

    public DelegateCommand SaveCommand { get; }

    public DelegateCommand SaveAsCommand { get; }

    public DelegateCommand LoadSampleCommand { get; }

    public DelegateCommand RunCommand { get; }

    public DelegateCommand RunSelectedNodeCommand { get; }

    public DelegateCommand RunToSelectedNodeCommand { get; }

    public DelegateCommand PauseCommand { get; }

    public DelegateCommand ResumeCommand { get; }

    public DelegateCommand StopCommand { get; }

    public DelegateCommand ResumeCheckpointCommand { get; }

    public DelegateCommand StepDebugCommand { get; }

    public DelegateCommand StopStepDebugCommand { get; }

    /// <summary>打开操作界面（HMI）设计器。</summary>
    public DelegateCommand OpenHmiCommand { get; }

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            var ids = await _checkpointStore.ListIncompleteRunIdsAsync().ConfigureAwait(true);
            RunCheckpoint? latest = null;

            foreach (var id in ids)
            {
                var checkpoint = await _checkpointStore.LoadAsync(id).ConfigureAwait(true);
                if (checkpoint is null) continue;
                if (latest is null || checkpoint.UpdatedAt > latest.UpdatedAt)
                {
                    latest = checkpoint;
                }
            }

            if (latest is not null)
            {
                _resumeRunId = latest.RunId;
                Hint = $"发现未完成的运行 {latest.RunId[..Math.Min(8, latest.RunId.Length)]}"
                       + $"（{latest.WorkflowName}，已完成 {latest.CompletedNodeIds.Count} 个节点），可点击“续跑”恢复。";
                RaisePropertyChanged(nameof(HasResumableRun));
                RaiseCommands();
            }
        }
        catch (Exception ex)
        {
            _log.Warn("扫描未完成检查点失败。", ex);
        }
    }

    public async Task<bool> RunAsync()
    {
        if (IsRunning) return false;

        if (_isStepDebugging)
        {
            _isStepDebugging = false;
            _stepOrder = new List<string>();
            _stepIndex = 0;
            StepDebugText = "未开始单步调试";
            RaisePropertyChanged(nameof(IsStepDebugging));
            RaiseCommands();
        }

        if (_document.Nodes.Count == 0)
        {
            Hint = "画布为空，请先拖入算法节点。";
            return false;
        }

        await PersistToRepositoryAsync().ConfigureAwait(true);
        Hint = "正在执行 DAG…";
        var summary = await _coordinator.RunAsync(resume: false).ConfigureAwait(true);

        if (summary is not null)
        {
            Hint = summary.Status == RunStatus.Completed
                ? $"运行完成，耗时 {summary.DurationMs:0} ms。"
                : summary.Error ?? $"运行结束：{summary.Status}";
        }

        _resumeRunId = _coordinator.HasResumableRun ? _coordinator.RunId : null;
        RaisePropertyChanged(nameof(HasResumableRun));
        return summary?.Status == RunStatus.Completed;
    }

    /// <summary>
    /// 运行当前选中节点。includeUpstream=false 时直接复用上次运行的中间结果作为输入。
    /// </summary>
    public async Task<bool> RunSelectedNodeAsync(bool includeUpstream)
    {
        if (IsRunning) return false;

        var node = _document.SelectedNode;
        if (node is null)
        {
            Hint = "请先在画布中选择一个节点。";
            return false;
        }

        await PersistToRepositoryAsync().ConfigureAwait(true);

        // 还没有任何中间结果时，“仅运行”没有可用输入，自动改为连同上游一起运行。
        if (!includeUpstream && !_coordinator.HasCachedOutputs)
        {
            includeUpstream = true;
            Hint = $"尚无缓存输入，改为运行到“{node.Name}”（包含所有上游）…";
        }
        else
        {
            Hint = includeUpstream
                ? $"正运行到“{node.Name}”（包含所有上游）…"
                : $"仅运行“{node.Name}”，输入使用上次运行结果…";
        }

        var summary = await _coordinator.RunNodeAsync(node, includeUpstream).ConfigureAwait(true);

        if (summary is not null)
        {
            Hint = summary.Status == RunStatus.Completed
                ? $"“{node.Name}”运行完成，耗时 {summary.DurationMs:0} ms。"
                : summary.Error ?? $"“{node.Name}”运行结束：{summary.Status}";
        }

        return summary?.Status == RunStatus.Completed;
    }

    /// <summary>运行指定节点（供操作界面等外部入口使用，不依赖当前选中项）。</summary>
    public async Task<bool> RunNodeAsync(NodeViewModel node, bool includeUpstream = true)
    {
        if (IsRunning || node is null) return false;

        await PersistToRepositoryAsync().ConfigureAwait(true);
        Hint = includeUpstream
            ? $"正运行到“{node.Name}”（包含所有上游）…"
            : $"仅运行“{node.Name}”，输入使用上次运行结果…";

        var summary = await _coordinator.RunNodeAsync(node, includeUpstream).ConfigureAwait(true);
        if (summary is not null)
        {
            Hint = summary.Status == RunStatus.Completed
                ? $"“{node.Name}”运行完成，耗时 {summary.DurationMs:0} ms。"
                : summary.Error ?? $"“{node.Name}”运行结束：{summary.Status}";
        }

        return summary?.Status == RunStatus.Completed;
    }

    private void OpenHmiStudio()
    {
        try
        {
            var window = new HmiStudioWindow(this);
            var owner = Application.Current?.MainWindow;
            if (owner is not null && !ReferenceEquals(owner, window))
            {
                window.Owner = owner;
            }

            window.ShowDialog();
            Hint = "操作界面设计器已关闭，布局已自动保存。";
        }
        catch (Exception ex)
        {
            _log.Error("打开操作界面设计器失败。", ex);
            MessageBox.Show($"打开操作界面设计器失败：{ex.Message}", "VisionFlow", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 单步调试：第一次点击时按拓扑顺序准备节点队列并清空旧缓存，
    /// 之后每次点击只执行下一个节点，输入使用前面步骤累积的中间结果与变量。
    /// </summary>
    public async Task<bool> StepDebugAsync()
    {
        if (IsRunning) return false;

        if (!_isStepDebugging)
        {
            var definition = _document.BuildDefinition();
            if (definition.Nodes.Count == 0)
            {
                Hint = "画布为空，请先拖入算法节点。";
                return false;
            }

            var analysis = DagAnalyzer.Analyze(definition);
            if (!analysis.IsValid)
            {
                Hint = analysis.Errors.FirstOrDefault() ?? "流程校验失败，无法单步调试。";
                return false;
            }

            _coordinator.ResetCachedOutputs();
            _document.ResetRunStates();
            _stepOrder = analysis.Levels.SelectMany(level => level).Select(n => n.Id).ToList();
            _stepIndex = 0;
            _isStepDebugging = true;
            RaisePropertyChanged(nameof(IsStepDebugging));
            RaiseCommands();
        }

        if (_stepIndex >= _stepOrder.Count)
        {
            FinishStepDebug("单步调试完成。");
            return true;
        }

        var nodeId = _stepOrder[_stepIndex];
        var node = _document.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (node is null)
        {
            _stepIndex++;
            return await StepDebugAsync().ConfigureAwait(true);
        }

        Hint = $"单步执行（{_stepIndex + 1}/{_stepOrder.Count}）：“{node.Name}”…";
        var summary = await _coordinator.RunNodeAsync(node, includeUpstream: false).ConfigureAwait(true);

        _stepIndex++;
        StepDebugText = $"单步 {_stepIndex}/{_stepOrder.Count} · {node.Name}"
                        + (summary is null
                            ? " · 执行失败"
                            : summary.Status == RunStatus.Completed ? " · 成功" : $" · {summary.Status}");

        if (summary is null || summary.Status is RunStatus.Failed or RunStatus.Cancelled)
        {
            var message = summary?.Error ?? "节点执行失败";
            FinishStepDebug($"单步调试中止：{message}");
            return false;
        }

        if (_stepIndex >= _stepOrder.Count)
        {
            FinishStepDebug($"单步调试完成，共 {_stepOrder.Count} 个节点。");
            return true;
        }

        Hint = $"{StepDebugText}，下一步：“{_document.Nodes.FirstOrDefault(n => n.Id == _stepOrder[_stepIndex])?.Name}”。";
        return true;
    }

    private void StopStepDebug()
    {
        if (!_isStepDebugging) return;
        FinishStepDebug("已停止单步调试。");
    }

    private void FinishStepDebug(string message)
    {
        _isStepDebugging = false;
        _stepOrder = new List<string>();
        _stepIndex = 0;
        Hint = message;
        StepDebugText = message;
        RaisePropertyChanged(nameof(IsStepDebugging));
        RaiseCommands();
    }

    public async Task<bool> ResumeRunAsync(string runId)
    {
        if (IsRunning || string.IsNullOrWhiteSpace(runId)) return false;

        try
        {
            var checkpoint = await _checkpointStore.LoadAsync(runId).ConfigureAwait(true);
            if (checkpoint is null)
            {
                Hint = $"找不到运行 {runId} 的检查点。";
                return false;
            }

            if (!string.Equals(checkpoint.WorkflowId, _document.WorkflowId, StringComparison.Ordinal))
            {
                var definition = await _workflowRepository.GetAsync(checkpoint.WorkflowId).ConfigureAwait(true);
                if (definition is null)
                {
                    Hint = $"检查点对应的流程“{checkpoint.WorkflowName}”已不存在，无法续跑。";
                    return false;
                }

                _document.Load(definition);
            }

            _document.MarkClean();
            await PersistToRepositoryAsync().ConfigureAwait(true);

            Hint = $"从检查点续跑：已完成 {checkpoint.CompletedNodeIds.Count} 个节点。";
            var summary = await _coordinator.RunAsync(resume: true, runId).ConfigureAwait(true);

            if (summary is not null)
            {
                Hint = summary.Status == RunStatus.Completed
                    ? $"续跑完成，耗时 {summary.DurationMs:0} ms。"
                    : summary.Error ?? $"续跑结束：{summary.Status}";
            }

            _resumeRunId = _coordinator.HasResumableRun ? _coordinator.RunId : null;
            RaisePropertyChanged(nameof(HasResumableRun));
            return summary?.Status == RunStatus.Completed;
        }
        catch (Exception ex)
        {
            _log.Error($"续跑失败：{runId}", ex);
            Hint = $"续跑失败：{ex.Message}";
            return false;
        }
    }

    public async Task ResumeLastRunAsync()
    {
        var runId = _coordinator.RunId ?? _resumeRunId;
        if (string.IsNullOrWhiteSpace(runId))
        {
            Hint = "没有可续跑的检查点。";
            return;
        }

        await ResumeRunAsync(runId).ConfigureAwait(true);
    }

    public async Task SaveAsync()
    {
        var path = _document.FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            path = PickSavePath();
            if (string.IsNullOrWhiteSpace(path)) return;
        }

        await SaveToAsync(path).ConfigureAwait(true);
    }

    public async Task SaveAsAsync()
    {
        var path = PickSavePath();
        if (string.IsNullOrWhiteSpace(path)) return;
        await SaveToAsync(path).ConfigureAwait(true);
    }

    public async Task OpenWorkflowAsync()
    {
        if (!ConfirmDiscardChanges()) return;

        var dialog = new OpenFileDialog
        {
            Title = "打开工作流",
            Filter = "VisionFlow 流程 (*.vflow.json)|*.vflow.json|JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            InitialDirectory = Directory.Exists(AppPaths.Workflows) ? AppPaths.Workflows : null
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            var definition = await _jsonStore.LoadAsync(dialog.FileName).ConfigureAwait(true);
            if (definition is null)
            {
                Hint = "文件内容不是有效的工作流定义。";
                return;
            }

            _document.Load(definition);
            _document.FilePath = dialog.FileName;
            _document.MarkClean();
            await PersistToRepositoryAsync().ConfigureAwait(true);
            Hint = $"已打开：{dialog.FileName}";
        }
        catch (Exception ex)
        {
            _log.Error("打开工作流失败。", ex);
            Hint = $"打开失败：{ex.Message}";
            MessageBox.Show($"打开工作流失败：{ex.Message}", "VisionFlow", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void NewWorkflow()
    {
        if (!ConfirmDiscardChanges()) return;

        _document.Load(new WorkflowDefinition
        {
            Name = "未命名流程",
            Description = "从左侧节点工具箱拖入算法节点，连接端口后运行。"
        });
        _document.FilePath = null;
        _document.MarkClean();
        Hint = "已新建空白流程。";
    }

    private void LoadSample()
    {
        if (!ConfirmDiscardChanges()) return;

        _document.Load(SampleWorkflows.CreateInspectionDemo());
        _document.FilePath = null;
        _document.MarkClean();
        Hint = "已载入示例流程：合成图像 → 灰度 → 滤波 → 阈值 → 轮廓/形状 → TCP 上报。";
        _ = PersistToRepositoryAsync();
    }

    private async Task SaveToAsync(string path)
    {
        try
        {
            var definition = _document.BuildDefinition();
            await _jsonStore.SaveAsync(definition, path).ConfigureAwait(true);
            _document.FilePath = path;
            _document.MarkClean();
            await PersistToRepositoryAsync().ConfigureAwait(true);
            Hint = $"已保存：{path}";
            RaisePropertyChanged(nameof(DocumentTitle));
        }
        catch (Exception ex)
        {
            _log.Error("保存工作流失败。", ex);
            Hint = $"保存失败：{ex.Message}";
            MessageBox.Show($"保存工作流失败：{ex.Message}", "VisionFlow", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task PersistToRepositoryAsync()
    {
        try
        {
            await _workflowRepository.SaveAsync(_document.BuildDefinition()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Warn("写入工作流数据库失败（不影响本地 JSON 保存）。", ex);
        }
    }

    private string? PickSavePath()
    {
        var safeName = SanitizeFileName(_document.WorkflowName);
        var dialog = new SaveFileDialog
        {
            Title = "保存工作流",
            Filter = "VisionFlow 流程 (*.vflow.json)|*.vflow.json|JSON 文件 (*.json)|*.json",
            DefaultExt = ".vflow.json",
            AddExtension = true,
            FileName = safeName + ".vflow.json",
            InitialDirectory = AppPaths.Workflows
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private bool ConfirmDiscardChanges()
    {
        if (!_document.IsDirty) return true;

        var result = MessageBox.Show(
            "当前流程有未保存的修改，是否继续？未保存的修改将丢失。",
            "VisionFlow",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        return result == MessageBoxResult.Yes;
    }

    private void OnRuntimeStateChanged()
    {
        RaisePropertyChanged(nameof(StatusText));
        RaisePropertyChanged(nameof(StatusMessage));
        RaisePropertyChanged(nameof(Progress));
        RaisePropertyChanged(nameof(IsRunning));
        RaisePropertyChanged(nameof(IsPaused));
        RaisePropertyChanged(nameof(CurrentRunId));
        RaisePropertyChanged(nameof(LastSummary));
        RaisePropertyChanged(nameof(LastRunText));
        RaisePropertyChanged(nameof(HasResumableRun));
        RaisePropertyChanged(nameof(CanRun));
        RaisePropertyChanged(nameof(CanRunSelectedNode));
        RaisePropertyChanged(nameof(CanStepDebug));
        RaiseCommands();
    }

    private void RaiseCommands()
    {
        NewCommand.RaiseCanExecuteChanged();
        OpenCommand.RaiseCanExecuteChanged();
        SaveCommand.RaiseCanExecuteChanged();
        SaveAsCommand.RaiseCanExecuteChanged();
        LoadSampleCommand.RaiseCanExecuteChanged();
        RunCommand.RaiseCanExecuteChanged();
        RunSelectedNodeCommand.RaiseCanExecuteChanged();
        RunToSelectedNodeCommand.RaiseCanExecuteChanged();
        PauseCommand.RaiseCanExecuteChanged();
        ResumeCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        ResumeCheckpointCommand.RaiseCanExecuteChanged();
        StepDebugCommand.RaiseCanExecuteChanged();
        StopStepDebugCommand.RaiseCanExecuteChanged();
        OpenHmiCommand.RaiseCanExecuteChanged();
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string((name ?? string.Empty).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "workflow" : safe;
    }
}
