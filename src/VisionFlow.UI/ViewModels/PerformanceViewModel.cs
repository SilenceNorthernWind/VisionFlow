using System.Collections.ObjectModel;
using System.IO;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Prism.Commands;
using Prism.Mvvm;
using SkiaSharp;
using VisionFlow.Core.Diagnostics;
using VisionFlow.UI.Localization;

namespace VisionFlow.UI.ViewModels;

public sealed class PerfRow
{
    public PerfRow(string name, string category, double durationMs, int count)
    {
        Name = name;
        Category = category;
        DurationMs = durationMs;
        Count = count;
    }

    public string Name { get; }

    public string Category { get; }

    public double DurationMs { get; }

    public int Count { get; }

    public string DurationText => $"{DurationMs:0.##}";
}

/// <summary>性能分析页：采样概览、耗时排行（LiveCharts 柱状图）、火焰图与 Trace 导出。</summary>
public sealed class PerformanceViewModel : BindableBase
{
    private PerfSnapshot _snapshot = new();
    private ISeries[] _series = Array.Empty<ISeries>();
    private Axis[] _xAxes = Array.Empty<Axis>();
    private Axis[] _yAxes = Array.Empty<Axis>();
    private string _statusText = Loc.T("perf.empty");
    private bool _hasData;

    public PerformanceViewModel()
    {
        RefreshCommand = new DelegateCommand(Refresh);
        ExportCommand = new DelegateCommand(Export);
        ClearCommand = new DelegateCommand(Clear);
        Refresh();
    }

    public PerfSnapshot Snapshot
    {
        get => _snapshot;
        private set
        {
            if (SetProperty(ref _snapshot, value))
            {
                RaisePropertyChanged(nameof(FlameSnapshot));
            }
        }
    }

    /// <summary>绑给火焰图控件（与 Snapshot 相同，单独暴露便于 XAML 语义清晰）。</summary>
    public PerfSnapshot FlameSnapshot => _snapshot;

    public ObservableCollection<PerfRow> Rows { get; } = new();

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

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool HasData
    {
        get => _hasData;
        private set => SetProperty(ref _hasData, value);
    }

    public string TotalText => $"{_snapshot.TotalMs:0.##} ms";

    public string SpanCountText => _snapshot.Spans.Count.ToString();

    public string ThreadCountText => _snapshot.ThreadCount.ToString();

    public DelegateCommand RefreshCommand { get; }

    public DelegateCommand ExportCommand { get; }

    public DelegateCommand ClearCommand { get; }

    public void Refresh()
    {
        Snapshot = PerfTrace.Snapshot();

        Rows.Clear();
        foreach (var (name, category, duration, count) in _snapshot.Aggregate())
        {
            Rows.Add(new PerfRow(name, category, duration, count));
        }

        HasData = Rows.Count > 0;
        StatusText = HasData
            ? Loc.T("perf.status", _snapshot.Spans.Count, _snapshot.ThreadCount)
            : Loc.T("perf.empty");

        RebuildChart();
        RaisePropertyChanged(nameof(TotalText));
        RaisePropertyChanged(nameof(SpanCountText));
        RaisePropertyChanged(nameof(ThreadCountText));
        RaisePropertyChanged(nameof(FlameSnapshot));
    }

    private void RebuildChart()
    {
        var top = Rows.Take(10).ToList();
        if (top.Count == 0)
        {
            Series = Array.Empty<ISeries>();
            XAxes = Array.Empty<Axis>();
            YAxes = Array.Empty<Axis>();
            return;
        }

        Series = new ISeries[]
        {
            new ColumnSeries<double>
            {
                Values = top.Select(r => r.DurationMs).ToArray(),
                Fill = new SolidColorPaint(SKColor.Parse("#4DD0E1")),
                MaxBarWidth = 26
            }
        };

        XAxes = new[]
        {
            new Axis
            {
                Labels = top.Select(r => r.Name).ToArray(),
                LabelsRotation = -25,
                TextSize = 9,
                SeparatorsPaint = null
            }
        };

        YAxes = new[]
        {
            new Axis
            {
                TextSize = 9,
                Labeler = value => $"{value:0}",
                SeparatorsPaint = new SolidColorPaint(SKColor.Parse("#33FFFFFF"))
            }
        };
    }

    private void Export()
    {
        if (!HasData)
        {
            StatusText = Loc.T("perf.export.empty");
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("perf.export.title"),
            Filter = Loc.T("perf.export.filter"),
            FileName = $"visionflow-trace-{DateTime.Now:yyyyMMdd-HHmmss}.json"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, PerfTrace.ToJson(_snapshot));
            StatusText = Loc.T("perf.export.success", dialog.FileName);
        }
        catch (Exception ex)
        {
            StatusText = Loc.T("perf.export.fail", ex.Message);
        }
    }

    private void Clear()
    {
        PerfTrace.Reset();
        Refresh();
    }
}
