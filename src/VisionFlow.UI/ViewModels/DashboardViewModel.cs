using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using Prism.Commands;
using Prism.Mvvm;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Models;
using VisionFlow.Engine;

namespace VisionFlow.UI.ViewModels;

public sealed class DashboardCategory
{
    public DashboardCategory(string name, int count)
    {
        Name = name;
        Count = count;
    }

    public string Name { get; }

    public int Count { get; }

    public string CountText => $"{Count} 个节点类型";
}

/// <summary>平台概览页：插件/流程/运行统计与最近运行。</summary>
public sealed class DashboardViewModel : BindableBase
{
    private readonly IAlgorithmRegistry _registry;
    private readonly IWorkflowRepository _workflows;
    private readonly IRunHistoryRepository _runs;
    private readonly ICheckpointStore _checkpoints;
    private readonly WorkflowDocument _document;
    private readonly WorkflowEditorViewModel _editor;
    private readonly Dispatcher _dispatcher;

    private int _workflowCount;
    private int _runCount;
    private int _checkpointCount;
    private string _lastRunText = "尚未运行";
    private string _successRateText = "--";
    private double _successRate;
    private bool _isLoading;
    private string _message = "统计信息会在每次运行结束后自动刷新。";

    public DashboardViewModel(
        IAlgorithmRegistry registry,
        IWorkflowRepository workflows,
        IRunHistoryRepository runs,
        ICheckpointStore checkpoints,
        WorkflowDocument document,
        WorkflowEditorViewModel editor,
        WorkflowEngine engine)
    {
        _registry = registry;
        _workflows = workflows;
        _runs = runs;
        _checkpoints = checkpoints;
        _document = document;
        _editor = editor;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        RecentRuns = new ObservableCollection<RunHistoryItem>();
        Categories = new ObservableCollection<DashboardCategory>();
        RefreshCommand = new DelegateCommand(async () => await RefreshAsync().ConfigureAwait(true));

        engine.RunHistorySaved += OnRunHistorySaved;
        RebuildCategories();
        _document.Changed += (_, _) =>
        {
            RaisePropertyChanged(nameof(NodeCount));
            RaisePropertyChanged(nameof(EdgeCount));
            RaisePropertyChanged(nameof(WorkflowTitle));
        };
    }

    public WorkflowEditorViewModel Editor => _editor;

    public int PluginCount => _registry.Types.Count;

    public int CategoryCount => _registry.Types.Select(t => t.Category).Distinct().Count();

    public int NodeCount => _document.Nodes.Count;

    public int EdgeCount => _document.Connections.Count;

    public int WorkflowCount
    {
        get => _workflowCount;
        private set => SetProperty(ref _workflowCount, value);
    }

    public int RunCount
    {
        get => _runCount;
        private set => SetProperty(ref _runCount, value);
    }

    public int CheckpointCount
    {
        get => _checkpointCount;
        private set => SetProperty(ref _checkpointCount, value);
    }

    public string WorkflowTitle => _document.WorkflowName;

    public string LastRunText
    {
        get => _lastRunText;
        private set => SetProperty(ref _lastRunText, value);
    }

    public string SuccessRateText
    {
        get => _successRateText;
        private set => SetProperty(ref _successRateText, value);
    }

    public double SuccessRate
    {
        get => _successRate;
        private set => SetProperty(ref _successRate, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public string Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    public ObservableCollection<RunHistoryItem> RecentRuns { get; }

    public ObservableCollection<DashboardCategory> Categories { get; }

    public DelegateCommand RefreshCommand { get; }

    public async Task RefreshAsync()
    {
        if (IsLoading) return;
        IsLoading = true;

        try
        {
            var workflows = await _workflows.ListAsync().ConfigureAwait(true);
            var runs = await _runs.ListAsync(20).ConfigureAwait(true);
            var checkpoints = await _checkpoints.ListIncompleteRunIdsAsync().ConfigureAwait(true);

            WorkflowCount = workflows.Count;
            RunCount = runs.Count;
            CheckpointCount = checkpoints.Count;

            RecentRuns.Clear();
            foreach (var run in runs)
            {
                RecentRuns.Add(new RunHistoryItem(run));
            }

            var latest = runs.FirstOrDefault();
            LastRunText = latest is null
                ? "尚未运行"
                : $"{latest.WorkflowName} · {latest.Status} · {latest.DurationMs:0} ms";

            var finished = runs.Where(r => r.Status is RunStatus.Completed or RunStatus.Failed).ToList();
            if (finished.Count == 0)
            {
                SuccessRate = 0;
                SuccessRateText = "--";
            }
            else
            {
                var succeeded = finished.Count(r => r.Status == RunStatus.Completed);
                SuccessRate = (double)succeeded / finished.Count;
                SuccessRateText = $"{SuccessRate * 100:0.#}%";
            }

            Message = $"已更新：{WorkflowCount} 个流程 / {RunCount} 次运行 / {CheckpointCount} 个未完成检查点。";
        }
        catch (Exception ex)
        {
            Message = $"刷新统计失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void RebuildCategories()
    {
        Categories.Clear();

        foreach (var group in _registry.Types.GroupBy(t => t.Category).OrderBy(g => g.Key))
        {
            Categories.Add(new DashboardCategory(group.Key, group.Count()));
        }

        RaisePropertyChanged(nameof(PluginCount));
        RaisePropertyChanged(nameof(CategoryCount));
    }

    private void OnRunHistorySaved(object? sender, RunSummary summary)
    {
        if (_dispatcher.HasShutdownStarted) return;

        if (_dispatcher.CheckAccess())
        {
            _ = RefreshAsync();
        }
        else
        {
            _dispatcher.BeginInvoke(new Action(() => _ = RefreshAsync()));
        }
    }
}
