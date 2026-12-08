using System.Globalization;

namespace VisionFlow.Sdk;

/// <summary>数据类型的种类，用于把 <see cref="VisionData"/> 向下转型前的判断。</summary>
public enum VisionDataKind
{
    Unknown = 0,
    Image,
    VisionResult,
    Pose,
    Geometry,
    Measurement,
    Color,
    Blob,
    Text,
    Aggregate,
    Point
}

/// <summary>一次运行的整体状态。</summary>
public enum VisionRunState
{
    Idle = 0,
    Running,
    Paused,
    Completed,
    Failed,
    Cancelled
}

/// <summary>单个节点的执行状态。</summary>
public enum VisionNodeState
{
    Idle = 0,
    Waiting,
    Running,
    Succeeded,
    Failed,
    Skipped,
    Paused,
    Cancelled
}

/// <summary>二维点。</summary>
public readonly struct VisionPoint : IEquatable<VisionPoint>
{
    public VisionPoint(double x, double y)
    {
        X = x;
        Y = y;
    }

    public double X { get; }

    public double Y { get; }

    public bool Equals(VisionPoint other) => X.Equals(other.X) && Y.Equals(other.Y);

    public override bool Equals(object? obj) => obj is VisionPoint other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(X, Y);

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"({X:0.###}, {Y:0.###})");
}

/// <summary>矩形区域（左上角 + 宽高，像素坐标）。</summary>
public readonly struct VisionRectangle
{
    public VisionRectangle(double x, double y, double width, double height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public double X { get; }

    public double Y { get; }

    public double Width { get; }

    public double Height { get; }

    public double Right => X + Width;

    public double Bottom => Y + Height;

    public VisionPoint Center => new(X + Width / 2, Y + Height / 2);

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"矩形 ({X:0.##},{Y:0.##}) {Width:0.##}×{Height:0.##}");
}

/// <summary>结构化结果中的单个目标，例如一个检测框、一段文字或一个匹配点。</summary>
public sealed class VisionResultItem
{
    public string Label { get; init; } = string.Empty;

    public double Score { get; init; }

    public double Angle { get; init; }

    public VisionPoint? Center { get; init; }

    public VisionRectangle? Roi { get; init; }

    public string Text { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, double> Metrics { get; init; } = EmptyMetrics.Value;

    public override string ToString()
        => string.IsNullOrWhiteSpace(Label) ? Center?.ToString() ?? "目标" : $"{Label} {Center}";
}

/// <summary>节点类型的元信息，用于确认工作流 JSON 中使用的 typeKey 是否存在。</summary>
public sealed class VisionNodeTypeInfo
{
    public string TypeKey { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string Category { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public IReadOnlyList<string> InputPorts { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> OutputPorts { get; init; } = Array.Empty<string>();

    public override string ToString() => $"{TypeKey} ({DisplayName} · {Category})";
}

/// <summary>
/// 一个视觉模块产出的结构化结果：ROI、中心点、角度、分数、判定、数量、文本、指标，
/// 以及从该模块输出中解析出的几何、测量、位姿、颜色、Blob、文字等具体数据类型。
/// </summary>
public sealed class VisionResult
{
    /// <summary>产出该结果的节点类型键，例如 <c>vision.contourmatch</c>。</summary>
    public string TypeKey { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public double Score { get; init; }

    public double Angle { get; init; }

    public double Scale { get; init; } = 1;

    public bool Passed { get; init; }

    public int Count { get; init; }

    public VisionPoint? Center { get; init; }

    public VisionRectangle? Roi { get; init; }

    public string Text { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, double> Metrics { get; init; } = EmptyMetrics.Value;

    public IReadOnlyList<VisionResultItem> Items { get; init; } = Array.Empty<VisionResultItem>();

    /// <summary>该节点的全部结构化输出，按端口名索引的数据对象。</summary>
    public IReadOnlyList<VisionData> Data { get; init; } = Array.Empty<VisionData>();

    /// <summary>中心点 X，没有中心点时退回 ROI 中心。</summary>
    public double X => Center?.X ?? Roi?.Center.X ?? 0;

    /// <summary>中心点 Y，没有中心点时退回 ROI 中心。</summary>
    public double Y => Center?.Y ?? Roi?.Center.Y ?? 0;

    /// <summary>结果点位：优先取中心点，其次取 ROI 中心。</summary>
    public VisionPoint Location => Center ?? Roi?.Center ?? new VisionPoint(0, 0);

    public VisionGeometryData? Geometry => Find<VisionGeometryData>();

    public VisionMeasurementData? Measurement => Find<VisionMeasurementData>();

    public VisionPoseData? Pose => Find<VisionPoseData>();

    public VisionColorData? Color => Find<VisionColorData>();

    public VisionBlobData? Blobs => Find<VisionBlobData>();

    public VisionTextData? Texts => Find<VisionTextData>();

    public VisionPointData? Point => Find<VisionPointData>();

    public VisionAggregateData? Aggregate => Find<VisionAggregateData>();

    public VisionImageData? Image => Find<VisionImageData>();

    /// <summary>按数据类型取第一个匹配的输出。</summary>
    public T? Find<T>() where T : VisionData
    {
        foreach (var item in Data)
        {
            if (item is T typed)
            {
                return typed;
            }
        }

        return null;
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(Label)) parts.Add(Label);
        if (Center is { } center) parts.Add($"中心{center}");
        else if (Roi is { } roi) parts.Add(roi.ToString());
        if (Angle != 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"角度 {Angle:0.##}°"));
        if (Score != 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"分数 {Score:0.###}"));
        parts.Add(Passed ? "合格" : "不合格");
        if (Count > 0) parts.Add($"数量 {Count}");
        if (!string.IsNullOrWhiteSpace(Text)) parts.Add(Text);
        return string.Join(" · ", parts);
    }
}

/// <summary>共享的空指标集合，避免每个对象重复分配。</summary>
internal static class EmptyMetrics
{
    public static readonly IReadOnlyDictionary<string, double> Value
        = new Dictionary<string, double>(0, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, double> Copy(IReadOnlyDictionary<string, double>? source)
        => source is null || source.Count == 0
            ? Value
            : new Dictionary<string, double>(source, StringComparer.OrdinalIgnoreCase);
}
