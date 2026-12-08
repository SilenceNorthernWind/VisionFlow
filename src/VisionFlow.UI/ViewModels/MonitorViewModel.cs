using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;
using SkiaSharp;
using VisionFlow.Core.Diagnostics;
using VisionFlow.Core.Models;
using VisionFlow.UI.Events;
using VisionFlow.UI.Imaging;

namespace VisionFlow.UI.ViewModels;

/// <summary>运行监控页：状态卡片、节点耗时图表、最终预览与指标。</summary>
public sealed class MonitorViewModel : BindableBase
{
    private readonly WorkflowDocument _document;
    private readonly IEventAggregator _events;
    private readonly ISystemResourceMonitor _resources;
    private readonly DispatcherTimer _resourceTimer;

    private SystemResourceSnapshot? _resourceSnapshot;
    private string _memoryTrendText = "正在采集系统资源…";
    private bool _memoryTrendSuspicious;
    private int _resourceTicks;

    private ISeries[] _series = Array.Empty<ISeries>();
    private Axis[] _xAxes = Array.Empty<Axis>();
    private Axis[] _yAxes = Array.Empty<Axis>();
    private string _statusText = "就绪";
    private double _progress;
    private bool _hasData;
    private RunSummary? _lastSummary;
    private BitmapSource? _finalPreview;

    public MonitorViewModel(
        WorkflowDocument document,
        IEventAggregator events,
        ISystemResourceMonitor resources)
    {
        _document = document;
        _events = events;
        _resources = resources;

        ResetMemoryBaselineCommand = new DelegateCommand(() =>
        {
            _resources.ResetBaseline();
            UpdateResources(forceTrend: true);
        });

        _resourceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _resourceTimer.Tick += (_, _) => UpdateResources();
        _resources.ResetBaseline();
        UpdateResources(forceTrend: true);
        _resourceTimer.Start();

        _events.GetEvent<RunStatusEvent>().Subscribe(OnRunStatus);
        _events.GetEvent<RunProgressEvent>().Subscribe(OnRunProgress);
        _events.GetEvent<RunCompletedEvent>().Subscribe(OnRunCompleted);
        _events.GetEvent<NodeStateEvent>().Subscribe(OnNodeState);

        SaveFinalCommand = new DelegateCommand(
            SaveFinal,
            () => FinalPreview is not null || _lastSummary?.FinalPreview is not null);

        RebuildChart();
    }

    public WorkflowDocument Document => _document;

    public ISeries[] Series
    {
        get => _series;
        private set => SetProperty(ref _series, value);
    }

    public Axis[] XAxes
    {
        get => _xAxes;
        private set => SetProperty(ref _xAxes, value);
    }

    public Axis[] YAxes
    {
        get => _yAxes;
        private set => SetProperty(ref _yAxes, value);
    }

    public bool HasData
    {
        get => _hasData;
        private set => SetProperty(ref _hasData, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public double Progress
    {
        get => _progress;
        private set
        {
            if (SetProperty(ref _progress, value))
            {
                RaisePropertyChanged(nameof(ProgressText));
            }
        }
    }

    public string ProgressText => $"{Progress * 100:0}%";

    public RunSummary? LastSummary
    {
        get => _lastSummary;
        private set
        {
            if (!SetProperty(ref _lastSummary, value)) return;
            RaisePropertyChanged(nameof(LastRunText));
            RaisePropertyChanged(nameof(SucceededCount));
            RaisePropertyChanged(nameof(FailedCount));
            RaisePropertyChanged(nameof(SkippedCount));
            RaisePropertyChanged(nameof(DurationText));
            RaisePropertyChanged(nameof(HasSummary));
        }
    }

    public bool HasSummary => _lastSummary is not null;

    public string LastRunText => _lastSummary is null
        ? "尚未运行"
        : $"{_lastSummary.WorkflowName} · {_lastSummary.Status}";

    public int SucceededCount => _lastSummary?.SucceededCount ?? _document.Nodes.Count(n => n.Status == NodeRunStatus.Succeeded);

    public int FailedCount => _lastSummary?.FailedCount ?? _document.Nodes.Count(n => n.Status == NodeRunStatus.Failed);

    public int SkippedCount => _lastSummary?.SkippedCount ?? _document.Nodes.Count(n => n.Status == NodeRunStatus.Skipped);

    public string DurationText => $"{(_lastSummary?.DurationMs ?? 0):0} ms";

    public BitmapSource? FinalPreview
    {
        get => _finalPreview;
        private set
        {
            if (!SetProperty(ref _finalPreview, value)) return;
            SaveFinalCommand.RaiseCanExecuteChanged();
        }
    }

    public DelegateCommand SaveFinalCommand { get; }

    public DelegateCommand ResetMemoryBaselineCommand { get; }

    /// <summary>最新一次系统资源采样；UI 通过子属性直接绑定，无需拆成多个通知。</summary>
    public SystemResourceSnapshot? Resources
    {
        get => _resourceSnapshot;
        private set => SetProperty(ref _resourceSnapshot, value);
    }

    public string MemoryTrendText
    {
        get => _memoryTrendText;
        private set => SetProperty(ref _memoryTrendText, value);
    }

    public bool MemoryTrendSuspicious
    {
        get => _memoryTrendSuspicious;
        private set => SetProperty(ref _memoryTrendSuspicious, value);
    }

    private void UpdateResources(bool forceTrend = false)
    {
        try
        {
            Resources = _resources.Sample();
            _resourceTicks++;

            if (forceTrend || _resourceTicks % 10 == 0)
            {
                var trend = _resources.AnalyzeTrend();
                MemoryTrendText = trend.Summary;
                MemoryTrendSuspicious = trend.Suspicious;
            }
        }
        catch (Exception ex)
        {
            MemoryTrendText = $"系统资源采样失败：{ex.Message}";
        }
    }

    public void Refresh()
    {
        RaisePropertyChanged(nameof(SucceededCount));
        RaisePropertyChanged(nameof(FailedCount));
        RaisePropertyChanged(nameof(SkippedCount));
        RebuildChart();
    }

    private void OnRunStatus(RunStatusMessage message)
    {
        StatusText = $"{message.Status} · {message.Message}";
        if (message.Status == RunStatus.Running)
        {
            Progress = 0;
        }
    }

    private void OnRunProgress(RunProgressMessage message)
    {
        Progress = message.Progress;
        if (!string.IsNullOrWhiteSpace(message.Message))
        {
            StatusText = message.Message;
        }
    }

    private void OnNodeState(NodeStateMessage message)
    {
        if (message.State.Status is NodeRunStatus.Succeeded or NodeRunStatus.Failed)
        {
            RebuildChart();
        }

        RaisePropertyChanged(nameof(SucceededCount));
        RaisePropertyChanged(nameof(FailedCount));
        RaisePropertyChanged(nameof(SkippedCount));
    }

    private void OnRunCompleted(RunSummary summary)
    {
        LastSummary = summary;
        Progress = 1;
        StatusText = summary.Error ?? $"运行结束 · {summary.Status}";
        FinalPreview = MatPreview.ToBitmapSource(summary.FinalPreview);
        RebuildChart();
    }

    private void SaveFinal()
    {
        ImageExport.Save(
            _lastSummary?.FinalPreview,
            FinalPreview,
            "最终结果_渲染图",
            "保存最终结果");
    }

    private void RebuildChart()
    {
        var nodes = _document.Nodes
            .Where(n => n.Status is NodeRunStatus.Succeeded or NodeRunStatus.Failed)
            .ToList();

        if (nodes.Count == 0)
        {
            Series = Array.Empty<ISeries>();
            XAxes = Array.Empty<Axis>();
            YAxes = Array.Empty<Axis>();
            HasData = false;
            return;
        }

        Series = new ISeries[]
        {
            new ColumnSeries<double>
            {
                Name = "节点耗时 (ms)",
                Values = nodes.Select(n => Math.Max(0, n.DurationMs)).ToArray(),
                Fill = new SolidColorPaint(SKColors.Cyan)
            }
        };

        XAxes = new[]
        {
            new Axis
            {
                Labels = nodes.Select(n => n.Name).ToArray(),
                LabelsPaint = new SolidColorPaint(SKColors.LightGray),
                SeparatorsPaint = new SolidColorPaint(new SKColor(38, 50, 56))
            }
        };

        YAxes = new[]
        {
            new Axis
            {
                LabelsPaint = new SolidColorPaint(SKColors.LightGray),
                SeparatorsPaint = new SolidColorPaint(new SKColor(38, 50, 56)),
                MinLimit = 0
            }
        };

        HasData = true;
    }
}
