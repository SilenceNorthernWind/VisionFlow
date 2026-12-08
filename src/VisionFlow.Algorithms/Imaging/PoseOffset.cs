using System.Globalization;
using System.Text.Json;
using OpenCvSharp;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>
/// 位置修正产生的二维位姿偏移：围绕基准点旋转、缩放后平移。
/// 后续节点的 ROI 与卡尺区域会读取该对象，跟随目标移动。
/// </summary>
public sealed class PoseOffset
{
    public double DeltaX { get; init; }

    public double DeltaY { get; init; }

    public double AngleDegrees { get; init; }

    public double Scale { get; init; } = 1;

    /// <summary>旋转/缩放基准点；小于 0 时使用图像中心。</summary>
    public double ReferenceX { get; init; } = -1;

    public double ReferenceY { get; init; } = -1;

    public bool IsIdentity => Math.Abs(DeltaX) < 1e-9
                              && Math.Abs(DeltaY) < 1e-9
                              && Math.Abs(AngleDegrees) < 1e-9
                              && Math.Abs(Scale - 1) < 1e-9;

    public PoseOffset WithReference(double x, double y)
        => new()
        {
            DeltaX = DeltaX,
            DeltaY = DeltaY,
            AngleDegrees = AngleDegrees,
            Scale = Scale,
            ReferenceX = x,
            ReferenceY = y
        };

    public Point Transform(Point point, int imageWidth, int imageHeight)
    {
        var refX = ReferenceX >= 0 ? ReferenceX : imageWidth / 2d;
        var refY = ReferenceY >= 0 ? ReferenceY : imageHeight / 2d;
        var radians = AngleDegrees * Math.PI / 180d;
        var cos = Math.Cos(radians) * Scale;
        var sin = Math.Sin(radians) * Scale;

        var x = point.X - refX;
        var y = point.Y - refY;

        return new Point(
            refX + x * cos - y * sin + DeltaX,
            refY + x * sin + y * cos + DeltaY);
    }

    /// <summary>把矩形四角映射后取轴对齐包围盒，保证仍可用于矩形 ROI 裁剪。</summary>
    public Rect Transform(Rect rect, int imageWidth, int imageHeight)
    {
        if (IsIdentity)
        {
            return rect;
        }

        var points = new[]
        {
            Transform(new Point(rect.X, rect.Y), imageWidth, imageHeight),
            Transform(new Point(rect.Right, rect.Y), imageWidth, imageHeight),
            Transform(new Point(rect.Right, rect.Bottom), imageWidth, imageHeight),
            Transform(new Point(rect.X, rect.Bottom), imageWidth, imageHeight)
        };

        var left = points.Min(p => p.X);
        var top = points.Min(p => p.Y);
        var right = points.Max(p => p.X);
        var bottom = points.Max(p => p.Y);

        var x = Math.Clamp((int)Math.Floor((double)left), 0, Math.Max(0, imageWidth - 1));
        var y = Math.Clamp((int)Math.Floor((double)top), 0, Math.Max(0, imageHeight - 1));
        var width = Math.Clamp((int)Math.Ceiling((double)(right - left)), 1, Math.Max(1, imageWidth - x));
        var height = Math.Clamp((int)Math.Ceiling((double)(bottom - top)), 1, Math.Max(1, imageHeight - y));
        return new Rect(x, y, width, height);
    }

    public string ToJson()
        => JsonSerializer.Serialize(new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["dx"] = DeltaX,
            ["dy"] = DeltaY,
            ["angle"] = AngleDegrees,
            ["scale"] = Scale,
            ["refX"] = ReferenceX,
            ["refY"] = ReferenceY
        });

    /// <summary>从轮廓匹配 / 位姿节点输出的 JSON 中读取偏移，字段缺失时使用默认值。</summary>
    public static PoseOffset FromJson(string? json, PoseOffset? fallback = null)
    {
        var result = fallback ?? new PoseOffset();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return new PoseOffset
            {
                DeltaX = Read(root, "dx", "DeltaX", "deltaX", "x") ?? result.DeltaX,
                DeltaY = Read(root, "dy", "DeltaY", "deltaY", "y") ?? result.DeltaY,
                AngleDegrees = Read(root, "angle", "Angle", "angleDeg", "AngleDegrees") ?? result.AngleDegrees,
                Scale = Read(root, "scale", "Scale") ?? result.Scale,
                ReferenceX = Read(root, "refX", "ReferenceX") ?? result.ReferenceX,
                ReferenceY = Read(root, "refY", "ReferenceY") ?? result.ReferenceY
            };
        }
        catch (JsonException)
        {
            return result;
        }
    }

    private static double? Read(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String
                && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        return null;
    }
}