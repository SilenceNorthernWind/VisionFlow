using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Prism.Commands;
using Prism.Mvvm;
using VisionFlow.Core.Models;
using VisionFlow.UI.Imaging;

namespace VisionFlow.UI.ViewModels;

public sealed class NodeViewModel : BindableBase
{
    public const double NodeWidth = 228;
    private const double HeaderHeight = 58;
    private const double PortRowHeight = 21;
    private const double BottomPadding = 12;

    private readonly Action _onChanged;
    private bool _isSelected;
    private NodeRunStatus _status = NodeRunStatus.Idle;
    private double _progress;
    private string? _message;
    private string? _error;
    private double _durationMs;
    private BitmapSource? _previewBitmap;
    private object? _rawPreview;
    private BitmapSource? _originalBitmap;
    private object? _rawOriginal;
    private string? _previewCaption;
    private Brush? _accentBrush;

    public NodeViewModel(NodeDefinition model, NodeTypeDescriptor type, Action onChanged)
    {
        Model = model;
        Type = type;
        _onChanged = onChanged;

        Inputs = CreatePorts(type.Inputs, isInput: true, collapseScalars: false);
        Outputs = CreatePorts(type.Outputs, isInput: false,
            collapseScalars: type.Outputs.Any(p => string.Equals(p.DataType, "VisionResult", StringComparison.OrdinalIgnoreCase)));
        Parameters = new ObservableCollection<ParameterViewModel>(
            type.Parameters.Where(p => !p.Hidden).Select(p => new ParameterViewModel(model, p, onChanged)));
        Metrics = new ObservableCollection<MetricItem>();
        ResultOutputs = new ObservableCollection<OutputItem>();

        SaveOriginalCommand = new DelegateCommand(
            () => ImageExport.Save(RawOriginal, OriginalBitmap, $"{Name}_原始图", "保存原始图"),
            () => HasOriginal);
        SaveRenderedCommand = new DelegateCommand(
            () => ImageExport.Save(RawPreview, PreviewBitmap, $"{Name}_渲染图", "保存渲染图"),
            () => HasRendered);

        CopyResultTextCommand = new DelegateCommand(
            () => CopyToClipboard(ResultText),
            () => HasResultText);
        CopyAllResultsCommand = new DelegateCommand(
            () => CopyToClipboard(BuildResultReport()),
            () => HasResultOutputs || HasResultText || Metrics.Count > 0 || !string.IsNullOrWhiteSpace(Error) || !string.IsNullOrWhiteSpace(Message));
        CopyErrorCommand = new DelegateCommand(
            () => CopyToClipboard(BuildErrorText()),
            () => !string.IsNullOrWhiteSpace(BuildErrorText()));

        if (string.IsNullOrWhiteSpace(Model.Name))
        {
            Model.Name = type.DisplayName;
        }
    }

    public NodeDefinition Model { get; }

    public NodeTypeDescriptor Type { get; }

    public ObservableCollection<PortViewModel> Inputs { get; }

    public ObservableCollection<PortViewModel> Outputs { get; }

    public ObservableCollection<ParameterViewModel> Parameters { get; }

    public ObservableCollection<MetricItem> Metrics { get; }

    /// <summary>节点输出端口的运行结果，供属性面板与运行监控展示。</summary>
    public ObservableCollection<OutputItem> ResultOutputs { get; }

    public bool HasResultOutputs => ResultOutputs.Count > 0;

    /// <summary>文本类结果，便于在监控面板直接看到选中模块输出的文字。</summary>
    public string ResultText => OutputItem.ExtractText(
        ResultOutputs.ToDictionary(o => o.Port, o => o.RawValue, StringComparer.OrdinalIgnoreCase)) ?? string.Empty;

    public bool HasResultText => !string.IsNullOrWhiteSpace(ResultText);

    public event EventHandler? Moved;

    public DelegateCommand SaveOriginalCommand { get; }

    public DelegateCommand SaveRenderedCommand { get; }

    /// <summary>复制 Text 结果。</summary>
    public DelegateCommand CopyResultTextCommand { get; }

    /// <summary>复制节点名、说明、指标与全部输出结果。</summary>
    public DelegateCommand CopyAllResultsCommand { get; }

    /// <summary>复制脚本或节点的报错信息。</summary>
    public DelegateCommand CopyErrorCommand { get; }

    /// <summary>可直接绑定的报错文本（优先 Error，其次 Message）。</summary>
    public string ErrorText => BuildErrorText() ?? string.Empty;

    public bool HasErrorText => ErrorText.Length > 0;

    public string Id => Model.Id;

    public string Name
    {
        get => Model.Name;
        set
        {
            if (Model.Name == value) return;
            Model.Name = value;
            RaisePropertyChanged();
            _onChanged();
        }
    }

    public string TypeKey => Model.TypeKey;

    public string TypeName => Type.DisplayName;

    public string TypeDescription => Type.Description;

    public string Icon => Type.Icon;

    public string AccentColor => Type.AccentColor;

    public Brush AccentBrush => _accentBrush ??= CreateBrush(Type.AccentColor);

    public double X
    {
        get => Model.X;
        set
        {
            if (Math.Abs(Model.X - value) < 0.01) return;
            Model.X = value;
            RaisePropertyChanged();
            Moved?.Invoke(this, EventArgs.Empty);
        }
    }

    public double Y
    {
        get => Model.Y;
        set
        {
            if (Math.Abs(Model.Y - value) < 0.01) return;
            Model.Y = value;
            RaisePropertyChanged();
            Moved?.Invoke(this, EventArgs.Empty);
        }
    }

    public double NodeHeight => HeaderHeight
                                + Math.Max(1, Math.Max(VisibleInputCount, VisibleOutputCount)) * PortRowHeight
                                + BottomPadding;

    /// <summary>画布上实际显示的输入端口数。</summary>
    public int VisibleInputCount => Inputs.Count(p => p.IsVisible);

    /// <summary>画布上实际显示的输出端口数（标量已折叠进结构化结果）。</summary>
    public int VisibleOutputCount => Outputs.Count(p => p.IsVisible);

    private ObservableCollection<PortViewModel> CreatePorts(
        IEnumerable<PortDefinition> definitions,
        bool isInput,
        bool collapseScalars)
    {
        var ports = new List<PortViewModel>();
        var row = 0;

        foreach (var definition in definitions)
        {
            var visible = !definition.Hidden
                          && (!collapseScalars || VisionResultPorts.IsStructured(definition.DataType));

            var port = new PortViewModel(this, definition, isInput, visible ? row : -1)
            {
                IsVisible = visible
            };

            if (visible)
            {
                row++;
            }

            ports.Add(port);
        }

        return new ObservableCollection<PortViewModel>(ports);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsEnabled
    {
        get => Model.IsEnabled;
        set
        {
            if (Model.IsEnabled == value) return;
            Model.IsEnabled = value;
            RaisePropertyChanged();
            _onChanged();
        }
    }

    public bool IsBreakpoint
    {
        get => Model.IsBreakpoint;
        set
        {
            if (Model.IsBreakpoint == value) return;
            Model.IsBreakpoint = value;
            RaisePropertyChanged();
            _onChanged();
        }
    }

    public NodeRunStatus Status
    {
        get => _status;
        set
        {
            if (!SetProperty(ref _status, value)) return;
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(IsRunning));
            RaisePropertyChanged(nameof(HasError));
            RaisePropertyChanged(nameof(IsSkipped));
            RaisePropertyChanged(nameof(SkipReason));
            RaisePropertyChanged(nameof(ToolTipText));
        }
    }

    public string StatusText => Status switch
    {
        NodeRunStatus.Waiting => "等待",
        NodeRunStatus.Running => "运行中",
        NodeRunStatus.Succeeded => "成功",
        NodeRunStatus.Failed => "失败",
        NodeRunStatus.Skipped => "跳过",
        NodeRunStatus.Paused => "断点",
        NodeRunStatus.Cancelled => "取消",
        _ => "就绪"
    };

    public bool IsRunning => Status == NodeRunStatus.Running;

    public bool HasError => Status == NodeRunStatus.Failed;

    public bool IsSkipped => Status == NodeRunStatus.Skipped;

    /// <summary>跳过原因（节点禁用 / 上游失败 / 条件分支未命中 等）。</summary>
    public string? SkipReason => IsSkipped ? Message : null;

    public string ToolTipText
    {
        get
        {
            var lines = new List<string>
            {
                Name,
                $"{TypeName} · {TypeKey}",
                $"状态：{StatusText}"
            };

            if (!string.IsNullOrWhiteSpace(Message))
            {
                lines.Add(Message!);
            }

            if (!string.IsNullOrWhiteSpace(Error))
            {
                lines.Add($"错误：{Error}");
            }

            if (!string.IsNullOrWhiteSpace(TypeDescription))
            {
                lines.Add(string.Empty);
                lines.Add(TypeDescription);
            }

            return string.Join('\n', lines);
        }
    }

    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    public string? Message
    {
        get => _message;
        set
        {
            if (!SetProperty(ref _message, value)) return;
            RaisePropertyChanged(nameof(SkipReason));
            RaisePropertyChanged(nameof(ToolTipText));
            RaiseErrorTextChanged();
        }
    }

    public string? Error
    {
        get => _error;
        set
        {
            if (SetProperty(ref _error, value))
            {
                RaisePropertyChanged(nameof(HasError));
                RaisePropertyChanged(nameof(ToolTipText));
                RaiseErrorTextChanged();
            }
        }
    }

    public double DurationMs
    {
        get => _durationMs;
        set
        {
            if (SetProperty(ref _durationMs, value))
            {
                RaisePropertyChanged(nameof(DurationText));
            }
        }
    }

    public string DurationText => DurationMs > 0 ? $"{DurationMs:0} ms" : string.Empty;

    public BitmapSource? PreviewBitmap
    {
        get => _previewBitmap;
        private set
        {
            if (!SetProperty(ref _previewBitmap, value)) return;
            RaisePropertyChanged(nameof(HasRendered));
            SaveRenderedCommand.RaiseCanExecuteChanged();
        }
    }

    public object? RawPreview
    {
        get => _rawPreview;
        private set
        {
            if (!SetProperty(ref _rawPreview, value)) return;
            RaisePropertyChanged(nameof(HasRendered));
            SaveRenderedCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>节点执行前的输入图像（原始图）。</summary>
    public BitmapSource? OriginalBitmap
    {
        get => _originalBitmap;
        private set
        {
            if (!SetProperty(ref _originalBitmap, value)) return;
            RaisePropertyChanged(nameof(HasOriginal));
            SaveOriginalCommand.RaiseCanExecuteChanged();
        }
    }

    public object? RawOriginal
    {
        get => _rawOriginal;
        private set
        {
            if (!SetProperty(ref _rawOriginal, value)) return;
            RaisePropertyChanged(nameof(HasOriginal));
            SaveOriginalCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasOriginal => _originalBitmap is not null || _rawOriginal is not null;

    public bool HasRendered => _previewBitmap is not null || _rawPreview is not null;

    public string? PreviewCaption
    {
        get => _previewCaption;
        private set => SetProperty(ref _previewCaption, value);
    }

    public void ApplyState(NodeExecutionState state, BitmapSource? preview, BitmapSource? inputPreview = null)
    {
        Status = state.Status;
        Progress = state.Progress;
        Message = state.Message;
        Error = state.Error;
        DurationMs = state.DurationMs;

        // 预览位图由后台渲染管线提供；这里不再同步转码，避免 UI 线程上的大图编解码。
        if (preview is not null || state.Preview is not null)
        {
            RawPreview = state.Preview ?? RawPreview;
            if (preview is not null)
            {
                PreviewBitmap = preview;
            }
        }

        if (inputPreview is not null || state.InputPreview is not null)
        {
            RawOriginal = state.InputPreview ?? RawOriginal;
            if (inputPreview is not null)
            {
                OriginalBitmap = inputPreview;
            }
        }

        if (state.Metrics.Count > 0)
        {
            Metrics.Clear();
            foreach (var pair in state.Metrics.OrderBy(p => p.Key))
            {
                Metrics.Add(new MetricItem(pair.Key, pair.Value));
            }
        }

        if (state.Outputs.Count > 0)
        {
            ResultOutputs.Clear();
            foreach (var pair in state.Outputs.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                ResultOutputs.Add(new OutputItem(pair.Key, pair.Value));
            }

            RaisePropertyChanged(nameof(HasResultOutputs));
            RaisePropertyChanged(nameof(ResultText));
            RaisePropertyChanged(nameof(HasResultText));
        }

        RefreshCopyCommands();
        RaiseErrorTextChanged();
    }

    public void ResetRunState()
    {
        Status = NodeRunStatus.Idle;
        Progress = 0;
        Message = null;
        Error = null;
        DurationMs = 0;
        Metrics.Clear();
        ResultOutputs.Clear();
        RaisePropertyChanged(nameof(HasResultOutputs));
        RaisePropertyChanged(nameof(ResultText));
        RaisePropertyChanged(nameof(HasResultText));
        RefreshCopyCommands();
        RaiseErrorTextChanged();
        PreviewCaption = null;
        PreviewBitmap = null;
        RawPreview = null;
        OriginalBitmap = null;
        RawOriginal = null;
    }

    public void SetPreviewCaption(string? caption) => PreviewCaption = caption;

    /// <summary>外部编辑器（如子工作流窗口）修改节点数据后，通知文档标记为已修改。</summary>
    public void NotifyChanged() => _onChanged();

    private void RaiseErrorTextChanged()
    {
        RaisePropertyChanged(nameof(ErrorText));
        RaisePropertyChanged(nameof(HasErrorText));
        CopyErrorCommand.RaiseCanExecuteChanged();
    }

    private void RefreshCopyCommands()
    {
        CopyResultTextCommand.RaiseCanExecuteChanged();
        CopyAllResultsCommand.RaiseCanExecuteChanged();
        CopyErrorCommand.RaiseCanExecuteChanged();
    }

    private string? BuildErrorText()
    {
        if (!string.IsNullOrWhiteSpace(Error))
        {
            return Error;
        }

        return Status == NodeRunStatus.Failed && !string.IsNullOrWhiteSpace(Message) ? Message : null;
    }

    /// <summary>把当前节点的说明、指标、输出与报错拼成一份可直接粘贴的文本。</summary>
    public string BuildResultReport()
    {
        var builder = new StringBuilder();
        builder.AppendLine($"节点：{Name}");
        builder.AppendLine($"类型：{TypeName}（{TypeKey}）");
        builder.AppendLine($"状态：{StatusText}");
        if (DurationMs > 0)
        {
            builder.AppendLine($"耗时：{DurationText}");
        }

        if (!string.IsNullOrWhiteSpace(TypeDescription))
        {
            builder.AppendLine($"说明：{TypeDescription}");
        }

        if (HasResultText)
        {
            builder.AppendLine();
            builder.AppendLine("Text 结果：");
            builder.AppendLine(ResultText);
        }

        if (Metrics.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("运行指标：");
            foreach (var metric in Metrics)
            {
                builder.AppendLine($"  {metric.Name} = {metric.Display}");
            }
        }

        if (ResultOutputs.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("输出结果：");
            foreach (var output in ResultOutputs)
            {
                builder.AppendLine($"  {output.Port} [{output.TypeName}] = {output.Value}");
            }
        }

        var error = BuildErrorText();
        if (!string.IsNullOrWhiteSpace(error))
        {
            builder.AppendLine();
            builder.AppendLine("错误：");
            builder.AppendLine(error);
        }

        return builder.ToString().TrimEnd();
    }

    private static void CopyToClipboard(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            // 剪贴板被其他进程占用时忽略，避免打断运行。
        }
    }

    private static Brush CreateBrush(string color)
    {
        try
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
        catch
        {
            return Brushes.SteelBlue;
        }
    }
}
