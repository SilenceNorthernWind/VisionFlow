using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using VisionFlow.Core.Models;

namespace VisionFlow.UI.ViewModels;

public sealed class PortViewModel : Prism.Mvvm.BindableBase
{
    private bool _isSnapTarget;
    private bool _isConnectCandidate;

    public PortViewModel(NodeViewModel node, PortDefinition descriptor, bool isInput, int index)
    {
        Node = node;
        Descriptor = descriptor;
        IsInput = isInput;
        Index = index;
    }

    public NodeViewModel Node { get; }

    public PortDefinition Descriptor { get; }

    public bool IsInput { get; }

    public int Index { get; internal set; }

    /// <summary>是否在画布上显示。隐藏的端口仍参与运行与旧连线，只是不占用显示行。</summary>
    public bool IsVisible { get; internal set; } = true;

    public string Name => Descriptor.Name;

    public string DisplayName => Descriptor.DisplayName;

    public string ToolTip => $"{Descriptor.Name} · {Descriptor.DataType}";

    /// <summary>连线拖动时，是否是可以落点的兼容端口（弱高亮）。</summary>
    public bool IsConnectCandidate
    {
        get => _isConnectCandidate;
        set => SetProperty(ref _isConnectCandidate, value);
    }

    /// <summary>当前距离鼠标最近、会被吸附的端口（强高亮）。</summary>
    public bool IsSnapTarget
    {
        get => _isSnapTarget;
        set => SetProperty(ref _isSnapTarget, value);
    }

    private double AnchorY => 58 + Index * 21 + 10;

    public System.Windows.Point AbsoluteAnchor => new(
        Node.X + (IsInput ? 0 : NodeViewModel.NodeWidth),
        Node.Y + AnchorY);

    public double RelativeAnchorX => IsInput ? 0 : NodeViewModel.NodeWidth;

    public double RelativeAnchorY => AnchorY;
}

public sealed class ConnectionViewModel : Prism.Mvvm.BindableBase
{
    private bool _isSelected;

    public ConnectionViewModel(
        EdgeDefinition model,
        NodeViewModel source,
        PortViewModel sourcePort,
        NodeViewModel target,
        PortViewModel targetPort)
    {
        Model = model;
        Source = source;
        SourcePort = sourcePort;
        Target = target;
        TargetPort = targetPort;
        Geometry = BuildGeometry(SourcePort.AbsoluteAnchor, TargetPort.AbsoluteAnchor);
    }

    public EdgeDefinition Model { get; }

    public string SourceNodeId => Source.Id;

    public string TargetNodeId => Target.Id;

    public NodeViewModel Source { get; }

    public PortViewModel SourcePort { get; }

    public NodeViewModel Target { get; }

    public PortViewModel TargetPort { get; }

    public Geometry Geometry { get; private set; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                RaisePropertyChanged(nameof(Stroke));
            }
        }
    }

    public Brush Stroke => IsSelected
        ? Converters.NodeStatusToBrushConverter.Freeze("#4DD0E1")
        : Converters.NodeStatusToBrushConverter.Freeze("#3E5561");

    public void Update()
    {
        Geometry = BuildGeometry(SourcePort.AbsoluteAnchor, TargetPort.AbsoluteAnchor);
        RaisePropertyChanged(nameof(Geometry));
    }

    public static Geometry BuildGeometry(System.Windows.Point start, System.Windows.Point end)
    {
        var offset = Math.Max(70, Math.Abs(end.X - start.X) * 0.5);
        var figure = new System.Windows.Media.PathFigure
        {
            StartPoint = start,
            IsClosed = false
        };
        figure.Segments.Add(new System.Windows.Media.BezierSegment(
            new System.Windows.Point(start.X + offset, start.Y),
            new System.Windows.Point(end.X - offset, end.Y),
            end,
            true));

        var geometry = new System.Windows.Media.PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }
}

public sealed class ParameterViewModel : Prism.Mvvm.BindableBase
{
    private readonly NodeDefinition _node;
    private readonly Action _onChanged;
    private string _value;

    public ParameterViewModel(NodeDefinition node, ParameterDefinition descriptor, Action onChanged)
    {
        _node = node;
        Descriptor = descriptor;
        _onChanged = onChanged;
        _value = node.Parameters.TryGetValue(descriptor.Key, out var existing)
            ? existing
            : descriptor.DefaultValue;
        if (!node.Parameters.ContainsKey(descriptor.Key))
        {
            node.Parameters[descriptor.Key] = _value;
        }

        BrowseCommand = new Prism.Commands.DelegateCommand(Browse, () => Kind is ParameterKind.FilePath or ParameterKind.FolderPath);
    }

    public ParameterDefinition Descriptor { get; }

    public string Key => Descriptor.Key;

    public string DisplayName => Descriptor.DisplayName;

    public ParameterKind Kind => Descriptor.Kind;

    public string? Description => Descriptor.Description;

    public string? Unit => Descriptor.Unit;

    public double Minimum => Descriptor.Min ?? 0;

    public double Maximum => Descriptor.Max ?? 100;

    public double Step => Descriptor.Step ?? 1;

    public IReadOnlyList<string> Options => Descriptor.Options;

    public bool IsFile => Kind == ParameterKind.FilePath;

    /// <summary>文件对话框过滤器：优先使用节点声明的过滤器，未声明时按通用图像过滤。</summary>
    public string FileFilter => string.IsNullOrWhiteSpace(Descriptor.Filter)
        ? "图像文件|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|所有文件|*.*"
        : Descriptor.Filter!;

    /// <summary>从过滤器第一段推断默认扩展名，用于对话框补全。</summary>
    private string DefaultExtension
    {
        get
        {
            var filter = FileFilter;
            var bar = filter.IndexOf('|');
            if (bar < 0) return string.Empty;
            var pattern = filter.IndexOf('|', bar + 1);
            var segment = pattern < 0 ? filter[(bar + 1)..] : filter[(bar + 1)..pattern];
            var first = segment.Split(';')[0].Trim();
            return first.StartsWith("*.", StringComparison.Ordinal) ? first[1..] : string.Empty;
        }
    }

    public Prism.Commands.DelegateCommand BrowseCommand { get; }

    public string Value
    {
        get => _value;
        set
        {
            value ??= string.Empty;
            if (!SetProperty(ref _value, value)) return;

            _node.Parameters[Key] = value;
            RaisePropertyChanged(nameof(BoolValue));
            RaisePropertyChanged(nameof(NumericValue));
            _onChanged();
        }
    }

    public bool BoolValue
    {
        get => bool.TryParse(Value, out var parsed) && parsed;
        set => Value = value ? "true" : "false";
    }

    public double NumericValue
    {
        get => double.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        set
        {
            var clamped = Math.Clamp(value, Minimum, Maximum);
            Value = Kind == ParameterKind.Integer
                ? Math.Round(clamped).ToString(CultureInfo.InvariantCulture)
                : clamped.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }

    private void Browse()
    {
        if (Kind == ParameterKind.FilePath)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择文件",
                Filter = FileFilter,
                DefaultExt = DefaultExtension
            };

            if (dialog.ShowDialog() == true)
            {
                Value = dialog.FileName;
            }
        }
    }
}

/// <summary>属性面板“图像来源”下拉项。Token 形如 auto 或“节点ID|端口名”。</summary>
public sealed class ImageSourceOption
{
    public ImageSourceOption(string displayName, string token)
    {
        DisplayName = displayName;
        Token = token;
    }

    public string DisplayName { get; }

    public string Token { get; }

    public override string ToString() => DisplayName;
}

public sealed class MetricItem
{
    public MetricItem(string name, double value)
    {
        Name = name;
        Value = value;
    }

    public string Name { get; }

    public double Value { get; }

    public string Display => $"{Value:0.###}";
}
