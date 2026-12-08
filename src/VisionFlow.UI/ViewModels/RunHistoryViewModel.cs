using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using Prism.Commands;
using Prism.Mvvm;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Models;
using VisionFlow.Engine;

namespace VisionFlow.UI.ViewModels;

public sealed class RunHistoryItem
{
    public RunHistoryItem(RunSummary summary)
    {
        Summary = summary;
    }

    public RunSummary Summary { get; }

    public string RunId => Summary.RunId;

    public string WorkflowName => string.IsNullOrWhiteSpace(Summary.WorkflowName) ? Summary.WorkflowId : Summary.WorkflowName;

    public string StatusText => Summary.Status switch
    {
        RunStatus.Running => "运行中",
        RunStatus.Paused => "已暂停",
        RunStatus.Completed => "已完成",
        RunStatus.Failed => "失败",
        RunStatus.Cancelled => "已取消",
        _ => "未知"
    };

    public string StatusColor => Summary.Status switch
    {
        RunStatus.Completed => "#66BB6A",
        RunStatus.Failed => "#EF5350",
        RunStatus.Cancelled => "#FFB74D",
        RunStatus.Running => "#29B6F6",
        RunStatus.Paused => "#FFD54F",
        _ => "#90A4AE"
    };

    public string StartedText => Summary.StartedAt.LocalDateTime.ToString("MM-dd HH:mm:ss");

    public string DurationText => $"{Summary.DurationMs:0} ms";

    public string CountText => $"成功 {Summary.SucceededCount} · 失败 {Summary.FailedCount} · 跳过 {Summary.SkippedCount}";

    public string? Error => Summary.Error;

    public bool HasError => !string.IsNullOrWhiteSpace(Summary.Error);

    public bool CanResume => Summary.Status is RunStatus.Failed or RunStatus.Cancelled or RunStatus.Paused;

    public IReadOnlyList<NodeRunSummary> Nodes => Summary.Nodes;
}

/// <summary>运行记录页：历史运行列表、节点明细、从检查点续跑。</summary>
public sealed class RunHistoryViewModel : BindableBase
{
    private readonly IRunHistoryRepository _runs;
    private readonly IWorkflowRepository _workflows;
    private readonly WorkflowDocument _document;
    private readonly WorkflowEditorViewModel _editor;
    private readonly Dispatcher _dispatcher;

    private RunHistoryItem? _selectedRun;
    private bool _isLoading;
    private string _message = "刷新以载入最近的运行记录。";

    public RunHistoryViewModel(
        IRunHistoryRepository runs,
        IWorkflowRepository workflows,
        WorkflowDocument document,
        WorkflowEditorViewModel editor,
        WorkflowEngine engine)
    {
        _runs = runs;
        _workflows = workflows;
        _document = document;
        _editor = editor;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        Runs = new ObservableCollection<RunHistoryItem>();

        RefreshCommand = new DelegateCommand(async () => await RefreshAsync().ConfigureAwait(true));
        ResumeSelectedCommand = new DelegateCommand(
            async () => await ResumeSelectedAsync().ConfigureAwait(true),
            () => SelectedRun is { CanResume: true } && !_editor.IsRunning);
        LoadSelectedWorkflowCommand = new DelegateCommand(
            async () => await LoadSelectedWorkflowAsync().ConfigureAwait(true),
            () => SelectedRun is not null);

        engine.RunHistorySaved += OnRunHistorySaved;
    }

    public ObservableCollection<RunHistoryItem> Runs { get; }

    public RunHistoryItem? SelectedRun
    {
        get => _selectedRun;
        set
        {
            if (!SetProperty(ref _selectedRun, value)) return;
            RaisePropertyChanged(nameof(HasSelection));
            RaisePropertyChanged(nameof(SelectedNodes));
            RaiseCommands();
        }
    }

    public bool HasSelection => SelectedRun is not null;

    public IReadOnlyList<NodeRunSummary> SelectedNodes => SelectedRun?.Nodes ?? Array.Empty<NodeRunSummary>();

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

    public bool HasRuns => Runs.Count > 0;

    public DelegateCommand RefreshCommand { get; }

    public DelegateCommand ResumeSelectedCommand { get; }

    public DelegateCommand LoadSelectedWorkflowCommand { get; }

    public async Task RefreshAsync()
    {
        if (IsLoading) return;
        IsLoading = true;

        try
        {
            var list = await _runs.ListAsync(100).ConfigureAwait(true);
            var selectedId = SelectedRun?.RunId;

            Runs.Clear();
            foreach (var summary in list)
            {
                Runs.Add(new RunHistoryItem(summary));
            }

            RaisePropertyChanged(nameof(HasRuns));
            SelectedRun = Runs.FirstOrDefault(r => r.RunId == selectedId) ?? Runs.FirstOrDefault();
            Message = Runs.Count == 0 ? "暂无运行记录。" : $"共 {Runs.Count} 条记录。";
        }
        catch (Exception ex)
        {
            Message = $"读取运行历史失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
            RaiseCommands();
        }
    }

    private async Task ResumeSelectedAsync()
    {
        if (SelectedRun is null) return;

        var item = SelectedRun;
        Message = $"正在从检查点续跑 {item.WorkflowName}…";
        var ok = await _editor.ResumeRunAsync(item.RunId).ConfigureAwait(true);
        Message = ok ? "续跑完成。" : _editor.Hint;
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task LoadSelectedWorkflowAsync()
    {
        if (SelectedRun is null) return;

        try
        {
            var definition = await _workflows.GetAsync(SelectedRun.Summary.WorkflowId).ConfigureAwait(true);
            if (definition is null)
            {
                Message = "历史库中找不到该运行对应的流程定义。";
                return;
            }

            _document.Load(definition);
            _document.FilePath = null;
            _document.MarkClean();
            Message = $"已载入流程“{definition.Name}”到编辑器。";
        }
        catch (Exception ex)
        {
            Message = $"载入流程失败：{ex.Message}";
        }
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

    private void RaiseCommands()
    {
        ResumeSelectedCommand.RaiseCanExecuteChanged();
        LoadSelectedWorkflowCommand.RaiseCanExecuteChanged();
    }
}
