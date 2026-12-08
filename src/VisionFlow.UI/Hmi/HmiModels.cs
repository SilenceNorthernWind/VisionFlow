using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace VisionFlow.UI.Hmi;

/// <summary>界面控件类型。运行时会按类型创建真实控件，设计器里显示同一套外观的静态预览。</summary>
public enum HmiControlKind
{
    Text,
    NumberInput,
    Button,
    Slider,
    ProgressBar,
    StatusLight,
    Image,
    Table
}

/// <summary>绑定方向：显示（读节点结果）、输入（写节点参数）、命令（触发运行）。</summary>
public enum HmiBindingDirection
{
    Display,
    Input,
    Command
}

/// <summary>显示/输入的数据来源。</summary>
public enum HmiBindingSource
{
    OutputPort,
    Parameter,
    Metric,
    Preview,
    Status
}

/// <summary>显示前的数据转换方式，与“数据转换”模块的常用语义保持一致。</summary>
public enum HmiValueConverterKind
{
    Raw,
    Number,
    Integer,
    Percent,
    BooleanText,
    Milliseconds
}

/// <summary>命令控件的触发范围。</summary>
public enum HmiTriggerScope
{
    Workflow,
    Node
}

/// <summary>带属性通知的模型基类，设计器与属性面板都依赖它实时刷新。</summary>
public abstract class HmiNotifyBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>一套操作界面：多页 + 当前选中页，可整体序列化为 *.hmi.json。</summary>
public sealed class HmiDocument : HmiNotifyBase
{
    /// <summary>当前程序支持的布局结构版本。新增字段时递增，并在 HmiLayoutStore 中补迁移步骤。</summary>
    public const int CurrentVersion = 2;

    private string _name = "操作界面";
    private int _selectedPageIndex;

    /// <summary>布局结构版本。旧文件缺省为 1，加载时逐级迁移。</summary>
    public int Version { get; set; } = 1;

    /// <summary>最后一次保存该布局的程序版本，便于排查兼容性问题。</summary>
    public string AppVersion { get; set; } = string.Empty;

    /// <summary>最后一次保存时间（本地时间序列化）。</summary>
    public DateTimeOffset? SavedAt { get; set; }

    /// <summary>运行模式下绑定值发生变化时是否短暂高亮闪烁。</summary>
    public bool HighlightChanges { get; set; } = true;

    /// <summary>加载时执行过的迁移说明，不参与序列化，仅供界面提示。</summary>
    [JsonIgnore]
    public List<string> MigrationNotes { get; set; } = new();

    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }

    /// <summary>绑定到的工作流 Id，便于按流程自动存取布局。</summary>
    public string WorkflowId { get; set; } = string.Empty;

    /// <summary>创建时的流程名称，工作流重命名后仍能提示用户。</summary>
    public string WorkflowName { get; set; } = string.Empty;

    public ObservableCollection<HmiPage> Pages { get; set; } = new();

    [JsonIgnore]
    public int SelectedPageIndex
    {
        get => _selectedPageIndex;
        set => Set(ref _selectedPageIndex, value);
    }

    [JsonIgnore]
    public string? FilePath { get; set; }

    [JsonIgnore]
    public HmiPage? SelectedPage => SelectedPageIndex >= 0 && SelectedPageIndex < Pages.Count
        ? Pages[SelectedPageIndex]
        : Pages.FirstOrDefault();

    public HmiPage EnsurePage()
    {
        if (Pages.Count == 0)
        {
            Pages.Add(new HmiPage { Name = "主界面" });
            SelectedPageIndex = 0;
        }

        if (SelectedPageIndex < 0 || SelectedPageIndex >= Pages.Count)
        {
            SelectedPageIndex = 0;
        }

        return Pages[SelectedPageIndex];
    }
}

/// <summary>一个界面页。尺寸与工作流画布解耦，运行时按实际窗口等比缩放显示。</summary>
public sealed class HmiPage : HmiNotifyBase
{
    private string _name = "主界面";
    private double _width = 1280;
    private double _height = 720;
    private string _background = string.Empty;

    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }

    public double Width
    {
        get => _width;
        set => Set(ref _width, Math.Max(320, value));
    }

    public double Height
    {
        get => _height;
        set => Set(ref _height, Math.Max(240, value));
    }

    /// <summary>页面背景色（#RRGGBB）。留空使用主题面板色。</summary>
    public string Background
    {
        get => _background;
        set => Set(ref _background, value ?? string.Empty);
    }

    public ObservableCollection<HmiControlModel> Controls { get; set; } = new();
}

/// <summary>界面控件模型：位置尺寸、外观、绑定配置都在这里，属性面板直接编辑。</summary>
public sealed class HmiControlModel : HmiNotifyBase
{
    private double _x;
    private double _y;
    private double _width = 160;
    private double _height = 32;
    private string _name = "控件";
    private string _text = string.Empty;
    private double _fontSize = 12;
    private string _foreground = string.Empty;
    private string _background = string.Empty;
    private string _unit = string.Empty;
    private double _minValue;
    private double _maxValue = 100;
    private double _step = 1;
    private int _digits = 2;
    private bool _readOnly;
    private HmiBinding _binding = new();

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public HmiControlKind Kind { get; set; }

    public string Name
    {
        get => _name;
        set => Set(ref _name, value ?? string.Empty);
    }

    public double X
    {
        get => _x;
        set => Set(ref _x, Math.Max(0, value));
    }

    public double Y
    {
        get => _y;
        set => Set(ref _y, Math.Max(0, value));
    }

    public double Width
    {
        get => _width;
        set => Set(ref _width, Math.Max(24, value));
    }

    public double Height
    {
        get => _height;
        set => Set(ref _height, Math.Max(18, value));
    }

    /// <summary>静态文本 / 按钮标题 / 输入框默认值。</summary>
    public string Text
    {
        get => _text;
        set => Set(ref _text, value ?? string.Empty);
    }

    public double FontSize
    {
        get => _fontSize;
        set => Set(ref _fontSize, Math.Clamp(value, 6, 96));
    }

    /// <summary>前景色（#RRGGBB）。留空使用主题文字色。</summary>
    public string Foreground
    {
        get => _foreground;
        set => Set(ref _foreground, value ?? string.Empty);
    }

    /// <summary>背景色（#RRGGBB）。留空使用主题卡片色。</summary>
    public string Background
    {
        get => _background;
        set => Set(ref _background, value ?? string.Empty);
    }

    public string Unit
    {
        get => _unit;
        set => Set(ref _unit, value ?? string.Empty);
    }

    public double MinValue
    {
        get => _minValue;
        set => Set(ref _minValue, value);
    }

    public double MaxValue
    {
        get => _maxValue;
        set => Set(ref _maxValue, value);
    }

    public double Step
    {
        get => _step;
        set => Set(ref _step, Math.Abs(value) < 1e-9 ? 1 : value);
    }

    public int Digits
    {
        get => _digits;
        set => Set(ref _digits, Math.Clamp(value, 0, 6));
    }

    public bool ReadOnly
    {
        get => _readOnly;
        set => Set(ref _readOnly, value);
    }

    public HmiBinding Binding
    {
        get => _binding;
        set => Set(ref _binding, value ?? new HmiBinding());
    }

    public HmiControlModel Clone()
    {
        var clone = (HmiControlModel)MemberwiseClone();
        clone.Id = Guid.NewGuid().ToString("N");
        clone.Binding = Binding.Clone();
        return clone;
    }
}

/// <summary>控件与工作流节点之间的绑定配置。</summary>
public sealed class HmiBinding : HmiNotifyBase
{
    private HmiBindingDirection _direction = HmiBindingDirection.Display;
    private HmiBindingSource _source = HmiBindingSource.OutputPort;
    private string _nodeId = string.Empty;
    private string _nodeName = string.Empty;
    private string _key = string.Empty;
    private HmiValueConverterKind _converter = HmiValueConverterKind.Raw;
    private string _prefix = string.Empty;
    private string _suffix = string.Empty;
    private bool _autoRun;
    private HmiTriggerScope _triggerScope = HmiTriggerScope.Workflow;

    public HmiBindingDirection Direction
    {
        get => _direction;
        set => Set(ref _direction, value);
    }

    public HmiBindingSource Source
    {
        get => _source;
        set => Set(ref _source, value);
    }

    public string NodeId
    {
        get => _nodeId;
        set => Set(ref _nodeId, value ?? string.Empty);
    }

    /// <summary>节点名称快照，节点被重命名或删除后仍能在绑定管理里看出原目标。</summary>
    public string NodeName
    {
        get => _nodeName;
        set => Set(ref _nodeName, value ?? string.Empty);
    }

    /// <summary>端口名 / 参数键 / 指标名。输出端口留空表示整个输出字典（表格用）。</summary>
    public string Key
    {
        get => _key;
        set => Set(ref _key, value ?? string.Empty);
    }

    public HmiValueConverterKind Converter
    {
        get => _converter;
        set => Set(ref _converter, value);
    }

    public string Prefix
    {
        get => _prefix;
        set => Set(ref _prefix, value ?? string.Empty);
    }

    public string Suffix
    {
        get => _suffix;
        set => Set(ref _suffix, value ?? string.Empty);
    }

    /// <summary>输入控件写回参数后自动触发一次运行。</summary>
    public bool AutoRun
    {
        get => _autoRun;
        set => Set(ref _autoRun, value);
    }

    public HmiTriggerScope TriggerScope
    {
        get => _triggerScope;
        set => Set(ref _triggerScope, value);
    }

    [JsonIgnore]
    public bool HasTarget => !string.IsNullOrWhiteSpace(NodeId);

    public HmiBinding Clone()
        => (HmiBinding)MemberwiseClone();

    public void Clear()
    {
        NodeId = string.Empty;
        NodeName = string.Empty;
        Key = string.Empty;
        Direction = HmiBindingDirection.Display;
        Source = HmiBindingSource.OutputPort;
        Converter = HmiValueConverterKind.Raw;
        Prefix = string.Empty;
        Suffix = string.Empty;
        AutoRun = false;
        TriggerScope = HmiTriggerScope.Workflow;
    }
}