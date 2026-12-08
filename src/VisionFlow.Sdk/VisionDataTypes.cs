using System.Globalization;

namespace VisionFlow.Sdk;

/// <summary>
/// 所有结构化输出的基类。每个具体子类对应一种数据类型，
/// 调用方可以先用 <see cref="Kind"/> 判断，再向下转型读取字段。
/// </summary>
public abstract class VisionData
{
    /// <summary>数据种类。</summary>
    public VisionDataKind Kind { get; protected init; }

    /// <summary>输出端口名，例如 <c>Result</c>、<c>Geometry</c>。</summary>
    public string PortName { get; internal set; } = string.Empty;

    /// <summary>产出该数据的节点 Id。</summary>
    public string SourceNodeId { get; internal set; } = string.Empty;

    /// <summary>产出该数据的节点名称。</summary>
    public string SourceNodeName { get; internal set; } = string.Empty;

    /// <summary>数据生成时间。</summary>
    public DateTimeOffset Timestamp { get; internal set; }

    /// <summary>把该数据摊平为数值指标，便于日志与统计。</summary>
    public abstract IReadOnlyDictionary<string, double> ToMetrics();

    public abstract override string ToString();
}

/// <summary>二维点位数据。</summary>
public sealed class VisionPointData : VisionData
{
    public VisionPointData()
    {
        Kind = VisionDataKind.Point;
    }
    public double X { get; init; }

    public double Y { get; init; }

    public VisionPoint Point => new(X, Y);

    public override IReadOnlyDictionary<string, double> ToMetrics()
        => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["X"] = X, ["Y"] = Y };

    public override string ToString() => Point.ToString();
}

/// <summary>位姿数据：位置、旋转角与尺度。</summary>
public sealed class VisionPoseData : VisionData
{
    public VisionPoseData()
    {
        Kind = VisionDataKind.Pose;
    }

    public double X { get; init; }

    public double Y { get; init; }

    /// <summary>旋转角，单位度。</summary>
    public double Angle { get; init; }

    public double Scale { get; init; } = 1;

    public override IReadOnlyDictionary<string, double> ToMetrics()
        => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["X"] = X,
            ["Y"] = Y,
            ["Angle"] = Angle,
            ["Scale"] = Scale
        };

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"位姿 ({X:0.###}, {Y:0.###}) 角度 {Angle:0.###}° 尺度 {Scale:0.###}");
}

/// <summary>几何结果：点、直线、圆、椭圆、轮廓、四边形共用。</summary>
public sealed class VisionGeometryData : VisionData
{
    public VisionGeometryData()
    {
        Kind = VisionDataKind.Geometry;
    }

    public string GeometryKind { get; init; } = "point";

    public int Count { get; init; }

    public double X { get; init; }

    public double Y { get; init; }

    public double X1 { get; init; }

    public double Y1 { get; init; }

    public double X2 { get; init; }

    public double Y2 { get; init; }

    public double Radius { get; init; }

    public double Width { get; init; }

    public double Height { get; init; }

    public double Angle { get; init; }

    public double Length { get; init; }

    public double Area { get; init; }

    public IReadOnlyList<VisionPoint> Points { get; init; } = Array.Empty<VisionPoint>();

    /// <summary>几何明细的 JSON 字符串。</summary>
    public string Details { get; init; } = "{}";

    public bool IsLine => GeometryKind.Contains("line", StringComparison.OrdinalIgnoreCase)
                          || GeometryKind.Contains("直线", StringComparison.OrdinalIgnoreCase);

    public bool IsCircle => GeometryKind.Contains("circle", StringComparison.OrdinalIgnoreCase)
                            || GeometryKind.Contains("圆", StringComparison.OrdinalIgnoreCase);

    public override IReadOnlyDictionary<string, double> ToMetrics()
    {
        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Count"] = Count,
            ["X"] = X,
            ["Y"] = Y,
            ["Radius"] = Radius,
            ["Width"] = Width,
            ["Height"] = Height,
            ["Angle"] = Angle,
            ["Length"] = Length,
            ["Area"] = Area
        };
        return metrics;
    }

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{GeometryKind} 点数 {Count} 位置 ({X:0.##}, {Y:0.##})");
}

/// <summary>测量结果：类型、实测值、规格上下限与判定。</summary>
public sealed class VisionMeasurementData : VisionData
{
    public VisionMeasurementData()
    {
        Kind = VisionDataKind.Measurement;
    }

    public string MeasureType { get; init; } = string.Empty;

    public double Value { get; init; }

    public double Min { get; init; }

    public double Max { get; init; }

    public string Unit { get; init; } = "px";

    public bool Passed { get; init; }

    public VisionGeometryData? A { get; init; }

    public VisionGeometryData? B { get; init; }

    public string Details { get; init; } = string.Empty;

    public override IReadOnlyDictionary<string, double> ToMetrics()
        => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Value"] = Value,
            ["Min"] = Min,
            ["Max"] = Max,
            ["Passed"] = Passed ? 1 : 0
        };

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{MeasureType} {Value:0.###}{Unit} [{(Passed ? "合格" : "不合格")}]");
}

/// <summary>颜色结果：十六进制、BGR 与亮度。</summary>
public sealed class VisionColorData : VisionData
{
    public VisionColorData()
    {
        Kind = VisionDataKind.Color;
    }

    public string Hex { get; init; } = string.Empty;

    public double B { get; init; }

    public double G { get; init; }

    public double R { get; init; }

    public double Brightness { get; init; }

    public string Region { get; init; } = string.Empty;

    public double Area { get; init; }

    public override IReadOnlyDictionary<string, double> ToMetrics()
        => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["B"] = B,
            ["G"] = G,
            ["R"] = R,
            ["Brightness"] = Brightness,
            ["Area"] = Area
        };

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Hex} 亮度 {Brightness:0.##}");
}

/// <summary>单个 Blob 目标。</summary>
public sealed class VisionBlobItem
{
    public double X { get; init; }

    public double Y { get; init; }

    public double Width { get; init; }

    public double Height { get; init; }

    public double Area { get; init; }

    public double Circularity { get; init; }

    public VisionRectangle Bounds => new(X, Y, Width, Height);

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"Blob ({X:0.##},{Y:0.##}) 面积 {Area:0.##}");
}

/// <summary>Blob 分析结果。</summary>
public sealed class VisionBlobData : VisionData
{
    public VisionBlobData()
    {
        Kind = VisionDataKind.Blob;
    }

    public int Count { get; init; }

    public double TotalArea { get; init; }

    public double MaxArea { get; init; }

    public bool Passed { get; init; }

    public IReadOnlyList<VisionBlobItem> Items { get; init; } = Array.Empty<VisionBlobItem>();

    public override IReadOnlyDictionary<string, double> ToMetrics()
        => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Count"] = Count,
            ["TotalArea"] = TotalArea,
            ["MaxArea"] = MaxArea,
            ["Passed"] = Passed ? 1 : 0
        };

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Count} 个 Blob，总面积 {TotalArea:0.##}");
}

/// <summary>单个文字区域。</summary>
public sealed class VisionTextRegion
{
    public double X { get; init; }

    public double Y { get; init; }

    public double Width { get; init; }

    public double Height { get; init; }

    public string Text { get; init; } = string.Empty;

    public double Score { get; init; }

    public VisionRectangle Bounds => new(X, Y, Width, Height);

    public override string ToString() => $"{Text}（{Score:0.##}）";
}

/// <summary>文字识别结果。</summary>
public sealed class VisionTextData : VisionData
{
    public VisionTextData()
    {
        Kind = VisionDataKind.Text;
    }

    public string Text { get; init; } = string.Empty;

    public double Score { get; init; }

    public int RegionCount { get; init; }

    public bool Passed { get; init; }

    public IReadOnlyList<VisionTextRegion> Regions { get; init; } = Array.Empty<VisionTextRegion>();

    public override IReadOnlyDictionary<string, double> ToMetrics()
        => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Score"] = Score,
            ["RegionCount"] = RegionCount,
            ["Passed"] = Passed ? 1 : 0
        };

    public override string ToString()
        => string.IsNullOrEmpty(Text) ? "（未识别到文本）" : Text;
}

/// <summary>结构化整体类：把多个来源的字段打包到一起。</summary>
public sealed class VisionAggregateData : VisionData
{
    public VisionAggregateData()
    {
        Kind = VisionDataKind.Aggregate;
    }

    /// <summary>字段名 → 字段值。</summary>
    public IReadOnlyDictionary<string, object?> Values { get; init; }
        = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>字段的 JSON 形式。</summary>
    public string Format { get; init; } = "{}";

    public override IReadOnlyDictionary<string, double> ToMetrics()
    {
        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Values)
        {
            if (value is IConvertible and not string and not bool)
            {
                try
                {
                    metrics[key] = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
                {
                }
            }
            else if (value is bool flag)
            {
                metrics[key] = flag ? 1 : 0;
            }
        }

        return metrics;
    }

    public override string ToString()
        => Values.Count == 0 ? "（空整体类）" : string.Join("; ", Values.Select(pair => $"{pair.Key}={pair.Value}"));
}

/// <summary>
/// 图像输出。不暴露任何图像库类型，只提供尺寸和落盘能力。
/// </summary>
public sealed class VisionImageData : VisionData
{
    private readonly object? _payload;

    internal VisionImageData(object? payload, int width, int height, int channels)
    {
        _payload = payload;
        Width = width;
        Height = height;
        Channels = channels;
        Kind = VisionDataKind.Image;
    }

    public int Width { get; }

    public int Height { get; }

    public int Channels { get; }

    /// <summary>把图像按扩展名编码落盘（.png/.jpg/.bmp 等），成功返回 true。</summary>
    public bool Save(string filePath)
        => ImageEncoding.TrySave(_payload, filePath);

    /// <summary>编码为字节数组（默认 PNG），无法编码时返回空数组。</summary>
    public byte[] ToBytes(string extension = ".png")
        => ImageEncoding.TryEncode(_payload, extension);

    public override IReadOnlyDictionary<string, double> ToMetrics()
        => new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Width"] = Width,
            ["Height"] = Height,
            ["Channels"] = Channels
        };

    public override string ToString() => $"{Width}×{Height}×{Channels}";
}
