using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace VisionFlow.Algorithms.Annotation;

/// <summary>粗检模型的任务类型。</summary>
public enum AnnotationModelTask
{
    Auto,
    Detect,
    Segment
}

/// <summary>YOLO / RF-DETR 的输出布局。</summary>
public enum AnnotationModelLayout
{
    Auto,
    YoloV5,
    YoloV8,
    Detr
}

/// <summary>SAM 精修设备。</summary>
public enum AnnotationDevice
{
    Cpu,
    Cuda
}

/// <summary>导出的数据集格式。</summary>
public enum AnnotationFormat
{
    YoloSeg,
    Coco
}

/// <summary>数据集切分。切分以图像为单位，同一张图的所有目标共享切分。</summary>
public enum AnnotationSplit
{
    Train,
    Valid,
    Test
}

/// <summary>目标来源。SAM 与人工精修只改边界，不改变类别。</summary>
public enum AnnotationObjectSource
{
    Auto,
    Sam,
    Manual
}

/// <summary>图像坐标系中的一个点（像素）。</summary>
public sealed class AnnotationPoint
{
    public AnnotationPoint()
    {
    }

    public AnnotationPoint(double x, double y)
    {
        X = x;
        Y = y;
    }

    public double X { get; set; }

    public double Y { get; set; }

    public AnnotationPoint Clone() => new(X, Y);
}

/// <summary>图像坐标系下的轴对齐包围盒，用于导出 bbox 与界面显示。</summary>
public sealed class AnnotationBounds
{
    public AnnotationBounds()
    {
    }

    public AnnotationBounds(double x, double y, double width, double height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public double X { get; set; }

    public double Y { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public double Right => X + Width;

    public double Bottom => Y + Height;

    public Rect ToRect()
        => new((int)Math.Round(X), (int)Math.Round(Y), Math.Max(1, (int)Math.Round(Width)), Math.Max(1, (int)Math.Round(Height)));
}

/// <summary>一个标注目标。多边形始终使用原图像素坐标，导出时再归一化。</summary>
public sealed class AnnotationObject : INotifyPropertyChanged
{
    private int _classId;
    private string _className = string.Empty;
    private double _score;
    private AnnotationObjectSource _source = AnnotationObjectSource.Auto;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public int ClassId
    {
        get => _classId;
        set => Set(ref _classId, value);
    }

    public string ClassName
    {
        get => _className;
        set => Set(ref _className, value);
    }

    public double Score
    {
        get => _score;
        set => Set(ref _score, value);
    }

    public AnnotationObjectSource Source
    {
        get => _source;
        set => Set(ref _source, value);
    }

    public List<AnnotationPoint> Polygon { get; set; } = new();

    [JsonIgnore]
    public AnnotationBounds Bounds => MaskGeometry.PolygonBounds(Polygon);

    [JsonIgnore]
    public double Area => MaskGeometry.PolygonArea(Polygon);

    [JsonIgnore]
    public bool IsValid => Polygon.Count >= 3 && Area > 0.5;

    public AnnotationObject Clone()
        => new()
        {
            Id = Id,
            ClassId = ClassId,
            ClassName = ClassName,
            Score = Score,
            Source = Source,
            Polygon = Polygon.Select(p => p.Clone()).ToList()
        };

    /// <summary>多边形被外部修改后通知界面刷新几何相关显示。</summary>
    public void NotifyGeometryChanged()
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Polygon)));

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>一张待标注图像及其目标集合。切分挂在图像上，目标自动继承。</summary>
public sealed class AnnotationImage : INotifyPropertyChanged
{
    private string _path = string.Empty;
    private string _fileName = string.Empty;
    private int _width;
    private int _height;
    private AnnotationSplit _split = AnnotationSplit.Train;
    private ObservableCollection<AnnotationObject> _objects = new();

    public AnnotationImage()
    {
        _objects.CollectionChanged += (_, _) => NotifyContentChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Path
    {
        get => _path;
        set
        {
            if (_path == value) return;
            _path = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Path)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
        }
    }

    public string FileName
    {
        get => _fileName;
        set
        {
            if (_fileName == value) return;
            _fileName = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FileName)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
        }
    }

    public int Width
    {
        get => _width;
        set => Set(ref _width, value);
    }

    public int Height
    {
        get => _height;
        set => Set(ref _height, value);
    }

    public AnnotationSplit Split
    {
        get => _split;
        set
        {
            if (_split == value) return;
            _split = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Split)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SplitText)));
        }
    }

    public ObservableCollection<AnnotationObject> Objects
    {
        get => _objects;
        set
        {
            if (ReferenceEquals(_objects, value)) return;
            _objects.CollectionChanged -= OnObjectsChanged;
            _objects = value ?? new ObservableCollection<AnnotationObject>();
            _objects.CollectionChanged += OnObjectsChanged;
            NotifyContentChanged();
        }
    }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(FileName)
        ? System.IO.Path.GetFileName(Path)
        : FileName;

    [JsonIgnore]
    public int ObjectCount => Objects.Count;

    [JsonIgnore]
    public string SplitText => Split switch
    {
        AnnotationSplit.Valid => "valid",
        AnnotationSplit.Test => "test",
        _ => "train"
    };

    public void NotifyContentChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ObjectCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SplitText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
    }

    private void OnObjectsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => NotifyContentChanged();

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>自动标注的全部可持久化设置。</summary>
public sealed class AnnotationInferenceOptions
{
    public string ModelPath { get; set; } = string.Empty;

    public AnnotationModelLayout Layout { get; set; } = AnnotationModelLayout.Auto;

    public AnnotationModelTask Task { get; set; } = AnnotationModelTask.Auto;

    public double Confidence { get; set; } = 0.25;

    public double NmsThreshold { get; set; } = 0.45;

    public double PixelConfidence { get; set; } = 0.5;

    public int InputSize { get; set; } = 640;

    public int MaxDetections { get; set; } = 100;

    public string ClassNamesPath { get; set; } = string.Empty;

    public string ClassNamesText { get; set; } = string.Empty;

    public bool UseSam { get; set; } = true;

    public AnnotationDevice SamDevice { get; set; } = AnnotationDevice.Cpu;

    public string SamModelPath { get; set; } = string.Empty;

    public string SamAssemblyPath { get; set; } = string.Empty;

    public double SamThreshold { get; set; } = 0.5;

    public int SamIterations { get; set; } = 5;

    public AnnotationFormat ExportFormat { get; set; } = AnnotationFormat.YoloSeg;

    public double TrainRatio { get; set; } = 0.7;

    public double ValidRatio { get; set; } = 0.2;

    public double TestRatio { get; set; } = 0.1;

    public int SplitSeed { get; set; } = 42;

    public string LastExportDirectory { get; set; } = string.Empty;

    /// <summary>兼容旧项目文件：授权确认已移除，默认即视为允许使用。</summary>
    public bool LicenseConfirmed { get; set; } = true;

    /// <summary>读取类别名称：优先类别文件，其次逗号/换行文本。</summary>
    public List<string> ResolveClassNames()
    {
        if (!string.IsNullOrWhiteSpace(ClassNamesPath) && File.Exists(ClassNamesPath))
        {
            try
            {
                var fromFile = File.ReadAllLines(ClassNamesPath)
                    .Select(line => line.Trim())
                    .Where(line => line.Length > 0)
                    .ToList();
                if (fromFile.Count > 0) return fromFile;
            }
            catch
            {
                // 文件不可读时退回文本。
            }
        }

        if (string.IsNullOrWhiteSpace(ClassNamesText)) return new List<string>();

        return ClassNamesText
            .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();
    }

    public AnnotationInferenceOptions Clone()
        => (AnnotationInferenceOptions)MemberwiseClone();
}

/// <summary>一个标注项目：类别表、图像、设置。</summary>
public sealed class AnnotationProject : INotifyPropertyChanged
{
    private string _name = "未命名标注项目";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    public List<string> ClassNames { get; set; } = new();

    public ObservableCollection<AnnotationImage> Images { get; set; } = new();

    public AnnotationInferenceOptions Settings { get; set; } = new();

    [JsonIgnore]
    public int ObjectCount => Images.Sum(image => image.Objects.Count);

    [JsonIgnore]
    public int AnnotatedImageCount => Images.Count(image => image.Objects.Count > 0);

    public AnnotationProject Clone()
        => new()
        {
            Name = Name,
            ClassNames = ClassNames.ToList(),
            Settings = Settings.Clone(),
            Images = new ObservableCollection<AnnotationImage>(Images.Select(image => new AnnotationImage
            {
                Id = image.Id,
                Path = image.Path,
                FileName = image.FileName,
                Width = image.Width,
                Height = image.Height,
                Split = image.Split,
                Objects = new ObservableCollection<AnnotationObject>(image.Objects.Select(o => o.Clone()))
            }))
        };
}

/// <summary>一次推理得到的目标，调用方负责释放 Mask。</summary>
public sealed class AnnotationDetection : IDisposable
{
    public int ClassId { get; set; }

    public double Score { get; set; }

    public Rect Box { get; set; }

    public List<AnnotationPoint> Polygon { get; set; } = new();

    public Mat? Mask { get; set; }

    public void Dispose()
    {
        Mask?.Dispose();
        Mask = null;
    }
}
