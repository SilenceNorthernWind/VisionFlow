using System.Globalization;
using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 几何测量：订阅上游几何特征/卡尺结果，计算点-点、点-圆、线-线、线-圆、圆-圆距离，
/// 输出数值、判定结果与明细，可直接进入条件分支或通信输出。
/// </summary>
[AlgorithmNode("vision.measure")]
public sealed class GeometryMeasureNode : AlgorithmNodeBase
{
    private static readonly string[] MeasureTypes =
    {
        "自动", "点-点", "点-圆", "线-线", "线-圆", "圆-圆"
    };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.measure",
        DisplayName = "几何测量",
        Category = "测量",
        Description = "读取上游几何结果（点/线/圆），计算距离或角度，并按上下限判定是否合格。",
        Icon = "RulerSquare",
        AccentColor = "#26A69A",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("A", "几何 A", "Any", true),
            new("B", "几何 B", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Measurement", "测量对象", "Measurement"),
            new("Value", "测量值", "Number"),
            new("Passed", "是否合格", "Number"),
            new("Type", "测量类型", "Text"),
            new("Details", "计算明细", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("MeasureType", "测量类型", MeasureTypes, "自动"),
            ParameterDefinition.Number("MinValue", "下限", -1_000_000, -1_000_000, 1_000_000, 0.01),
            ParameterDefinition.Number("MaxValue", "上限", 1_000_000, -1_000_000, 1_000_000, 0.01),
            ParameterDefinition.Text("Unit", "单位", "px"),
            ParameterDefinition.Boolean("DrawAnnotations", "绘制测量标注", true)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var a = ParseGeometryInput(context.GetInput("A"));
        var b = ParseGeometryInput(context.GetInput("B"));

        if (a is null || b is null)
        {
            return Task.FromResult(Fail("无法解析测量输入，请把“几何特征”节点的“几何对象”端口连接到 A/B，也兼容旧流程的 Details 端口或卡尺 Distance 输出"));
        }

        var requested = context.Parameters.GetString("MeasureType", "自动");
        var measureType = string.Equals(requested, "自动", StringComparison.OrdinalIgnoreCase)
            ? InferType(a, b)
            : requested;

        double value;
        string detail;

        try
        {
            (value, detail) = measureType switch
            {
                "点-圆" => MeasurePointCircle(a, b),
                "圆-点" => MeasurePointCircle(b, a),
                "线-线" => MeasureLineLine(a, b),
                "线-圆" => MeasureLineCircle(a, b),
                "圆-线" => MeasureLineCircle(b, a),
                "圆-圆" => MeasureCircleCircle(a, b),
                _ => MeasurePointPoint(a, b)
            };
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult(Fail(ex.Message));
        }

        var minValue = context.Parameters.GetDouble("MinValue", -1_000_000);
        var maxValue = context.Parameters.GetDouble("MaxValue", 1_000_000);
        if (maxValue < minValue)
        {
            (minValue, maxValue) = (maxValue, minValue);
        }

        var passed = value >= minValue && value <= maxValue ? 1d : 0d;
        var unit = context.Parameters.GetString("Unit", "px");
        var details = JsonSerializer.Serialize(new
        {
            type = measureType,
            value,
            unit,
            min = minValue,
            max = maxValue,
            passed = passed > 0,
            detail,
            a = a.ToJsonObject(),
            b = b.ToJsonObject()
        });

        Mat? annotated = null;
        if (context.Parameters.GetBool("DrawAnnotations", true) && GetImage(context) is { } source)
        {
            annotated = EnsureBgr(source);
            DrawGeometry(annotated, a, new Scalar(0, 220, 255), "A");
            DrawGeometry(annotated, b, new Scalar(80, 230, 120), "B");
            DrawMeasureLabel(annotated, a, b, $"{value:0.###} {unit}", passed > 0);
        }

        var image = annotated is not null
            ? Wrap(annotated)
            : context.GetInput("Image") switch
            {
                Mat mat => new OpenCvImagePayload(mat),
                _ => context.GetInput("Image")
            };

        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Value"] = value,
            ["Passed"] = passed,
            ["Min"] = minValue,
            ["Max"] = maxValue
        };

        var measurement = new MeasurementData
        {
            MeasureType = measureType,
            Value = value,
            Min = minValue,
            Max = maxValue,
            Unit = unit,
            Passed = passed > 0,
            A = a.ToGeometryData(),
            B = b.ToGeometryData(),
            Details = details,
            SourceNodeId = context.Node.Id,
            SourceNodeName = context.Node.Name
        };

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = image,
                ["Measurement"] = measurement,
                ["Value"] = value,
                ["Passed"] = passed,
                ["Type"] = measureType,
                ["Details"] = details
            },
            image,
            metrics));
    }

    /// <summary>
/// A/B 输入端同时接受类型化几何对象、旧版 Details JSON 文本和纯数值（作为点坐标）。
/// </summary>
private static GeometryValue? ParseGeometryInput(object? value)
{
    if (value is GeometryData geometry)
    {
        return GeometryValue.FromGeometry(geometry);
    }

    if (value is double or float or int or long or decimal)
    {
        return GeometryValue.Parse(value);
    }

    return GeometryData.Parse(value) is { } parsed
        ? GeometryValue.FromGeometry(parsed)
        : GeometryValue.Parse(value);
}

private static void DrawGeometry(Mat image, GeometryValue geometry, Scalar color, string tag)
    {
        switch (geometry.Kind)
        {
            case GeometryKind.Line:
                var p1 = new Point((int)Math.Round(geometry.X1), (int)Math.Round(geometry.Y1));
                var p2 = new Point((int)Math.Round(geometry.X2), (int)Math.Round(geometry.Y2));
                Cv2.Line(image, p1, p2, color, 2, LineTypes.AntiAlias);
                PutTag(image, new Point((p1.X + p2.X) / 2, (p1.Y + p2.Y) / 2), tag, color);
                break;
            case GeometryKind.Circle:
                var center = new Point((int)Math.Round(geometry.X), (int)Math.Round(geometry.Y));
                var radius = Math.Max(1, (int)Math.Round(geometry.Radius));
                Cv2.Circle(image, center, radius, color, 2, LineTypes.AntiAlias);
                DrawCross(image, center, color);
                PutTag(image, center, tag, color);
                break;
            default:
                var point = new Point((int)Math.Round(geometry.X), (int)Math.Round(geometry.Y));
                Cv2.Circle(image, point, 8, color, 1, LineTypes.AntiAlias);
                DrawCross(image, point, color);
                PutTag(image, point, tag, color);
                break;
        }
    }

    private static void DrawMeasureLabel(Mat image, GeometryValue a, GeometryValue b, string text, bool passed)
    {
        var start = Anchor(a);
        var end = Anchor(b);
        Cv2.Line(image, start, end, new Scalar(180, 180, 180), 1, LineTypes.AntiAlias);

        const double scale = 0.65;
        var size = Cv2.GetTextSize(text, HersheyFonts.HersheySimplex, scale, 2, out var baseline);
        var mid = new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2);
        var x = Math.Clamp(mid.X - size.Width / 2, 4, Math.Max(4, image.Width - size.Width - 8));
        var y = Math.Clamp(mid.Y - 14, size.Height + 8, Math.Max(size.Height + 8, image.Height - 8));

        Cv2.Rectangle(image,
            new Rect(x - 4, y - size.Height - 4, size.Width + 8, size.Height + baseline + 8),
            new Scalar(28, 28, 28),
            -1);
        Cv2.PutText(image, text, new Point(x, y), HersheyFonts.HersheySimplex, scale,
            passed ? new Scalar(80, 230, 120) : new Scalar(60, 60, 235), 2, LineTypes.AntiAlias);
    }

    private static Point Anchor(GeometryValue geometry) => geometry.Kind switch
    {
        GeometryKind.Line => new Point((int)Math.Round((geometry.X1 + geometry.X2) / 2), (int)Math.Round((geometry.Y1 + geometry.Y2) / 2)),
        _ => new Point((int)Math.Round(geometry.X), (int)Math.Round(geometry.Y))
    };

    private static void DrawCross(Mat image, Point center, Scalar color)
    {
        const int size = 6;
        Cv2.Line(image, new Point(center.X - size, center.Y), new Point(center.X + size, center.Y), color, 1);
        Cv2.Line(image, new Point(center.X, center.Y - size), new Point(center.X, center.Y + size), color, 1);
    }

    private static void PutTag(Mat image, Point anchor, string tag, Scalar color)
    {
        var origin = new Point(anchor.X + 8, anchor.Y - 8);
        origin.X = Math.Clamp(origin.X, 2, Math.Max(2, image.Width - 18));
        origin.Y = Math.Clamp(origin.Y, 14, Math.Max(14, image.Height - 4));
        Cv2.PutText(image, tag, origin, HersheyFonts.HersheySimplex, 0.6, color, 2, LineTypes.AntiAlias);
    }

    private static string InferType(GeometryValue a, GeometryValue b)
    {
        if (a.Kind == GeometryKind.Circle && b.Kind == GeometryKind.Circle) return "圆-圆";
        if (a.Kind == GeometryKind.Line && b.Kind == GeometryKind.Line) return "线-线";
        if (a.Kind == GeometryKind.Line && b.Kind == GeometryKind.Circle) return "线-圆";
        if (a.Kind == GeometryKind.Circle && b.Kind == GeometryKind.Line) return "圆-线";
        if (a.Kind == GeometryKind.Circle || b.Kind == GeometryKind.Circle) return "点-圆";
        return "点-点";
    }

    private static (double Value, string Detail) MeasurePointPoint(GeometryValue a, GeometryValue b)
    {
        var value = Distance(a.X, a.Y, b.X, b.Y);
        return (value, $"两点距离 {value:0.###}");
    }

    private static (double Value, string Detail) MeasurePointCircle(GeometryValue point, GeometryValue circle)
    {
        if (circle.Kind != GeometryKind.Circle)
        {
            throw new InvalidOperationException("“点-圆”测量需要其中一个输入为圆");
        }

        var centerDistance = Distance(point.X, point.Y, circle.X, circle.Y);
        var gap = centerDistance - circle.Radius;
        return (gap, $"点 {point.X:0.##},{point.Y:0.##} 到圆心 {circle.X:0.##},{circle.Y:0.##} 距离 {centerDistance:0.###}，减去半径 {circle.Radius:0.###}");
    }

    private static (double Value, string Detail) MeasureCircleCircle(GeometryValue a, GeometryValue b)
    {
        if (a.Kind != GeometryKind.Circle || b.Kind != GeometryKind.Circle)
        {
            throw new InvalidOperationException("“圆-圆”测量需要两个输入都是圆");
        }

        var centerDistance = Distance(a.X, a.Y, b.X, b.Y);
        var gap = centerDistance - a.Radius - b.Radius;
        return (gap, $"圆心距 {centerDistance:0.###} - 半径 {a.Radius:0.###} - {b.Radius:0.###}");
    }

    private static (double Value, string Detail) MeasureLineCircle(GeometryValue line, GeometryValue circle)
    {
        if (line.Kind != GeometryKind.Line || circle.Kind != GeometryKind.Circle)
        {
            throw new InvalidOperationException("“线-圆”测量需要线 + 圆");
        }

        var distance = PointToLineDistance(circle.X, circle.Y, line);
        var gap = distance - circle.Radius;
        return (gap, $"圆心到直线距离 {distance:0.###} - 半径 {circle.Radius:0.###}");
    }

    private static (double Value, string Detail) MeasureLineLine(GeometryValue a, GeometryValue b)
    {
        if (a.Kind != GeometryKind.Line || b.Kind != GeometryKind.Line)
        {
            throw new InvalidOperationException("“线-线”测量需要两个输入都是直线");
        }

        var angleA = Math.Atan2(a.Y2 - a.Y1, a.X2 - a.X1);
        var angleB = Math.Atan2(b.Y2 - b.Y1, b.X2 - b.X1);
        var angle = Math.Abs(angleA - angleB) * 180 / Math.PI;
        angle %= 180;
        if (angle > 90) angle = 180 - angle;

        if (angle < 0.5)
        {
            var distance = PointToLineDistance((a.X1 + a.X2) / 2d, (a.Y1 + a.Y2) / 2d, b);
            return (distance, $"平行线距离 {distance:0.###}");
        }

        return (angle, $"两直线夹角 {angle:0.###}°");
    }

    private static double Distance(double x1, double y1, double x2, double y2)
        => Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

    private static double PointToLineDistance(double x, double y, GeometryValue line)
    {
        var dx = line.X2 - line.X1;
        var dy = line.Y2 - line.Y1;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-6)
        {
            return Distance(x, y, line.X1, line.Y1);
        }

        return Math.Abs(dy * x - dx * y + line.X2 * line.Y1 - line.Y2 * line.X1) / length;
    }

    private enum GeometryKind
    {
        Point,
        Line,
        Circle
    }

    private sealed class GeometryValue
    {
        public GeometryKind Kind { get; private init; }

        public double X { get; private init; }

        public double Y { get; private init; }

        public double Radius { get; private init; }

        public double X1 { get; private init; }

        public double Y1 { get; private init; }

        public double X2 { get; private init; }

        public double Y2 { get; private init; }

        public static GeometryValue? Parse(object? value)
        {
            if (value is null)
            {
                return null;
            }

            if (value is string text)
            {
                return ParseJson(text);
            }

            if (value is GeometryValue geometry)
            {
                return geometry;
            }

            if (value is double or float or int or long or decimal)
            {
                return new GeometryValue
                {
                    Kind = GeometryKind.Point,
                    X = Convert.ToDouble(value, CultureInfo.InvariantCulture)
                };
            }

            try
            {
                return ParseJson(JsonSerializer.Serialize(value));
            }
            catch
            {
                return null;
            }
        }

        public object ToJsonObject() => Kind switch
        {
            GeometryKind.Circle => new { kind = "circle", cx = X, cy = Y, r = Radius },
            GeometryKind.Line => new { kind = "line", x1 = X1, y1 = Y1, x2 = X2, y2 = Y2 },
            _ => new { kind = "point", x = X, y = Y }
        };

        public static GeometryValue FromGeometry(GeometryData geometry)
            => new()
            {
                Kind = geometry.IsLine ? GeometryKind.Line
                    : geometry.IsCircle ? GeometryKind.Circle
                    : GeometryKind.Point,
                X = geometry.X,
                Y = geometry.Y,
                Radius = geometry.Radius,
                X1 = geometry.X1,
                Y1 = geometry.Y1,
                X2 = geometry.X2,
                Y2 = geometry.Y2
            };

        public GeometryData ToGeometryData()
        {
            if (Kind == GeometryKind.Circle)
            {
                return new GeometryData
                {
                    GeometryKind = "circle",
                    X = X,
                    Y = Y,
                    Radius = Radius,
                    Width = Radius * 2,
                    Height = Radius * 2,
                    Count = 1,
                    Points = new[] { new PointData(X, Y) }
                };
            }

            if (Kind == GeometryKind.Line)
            {
                return new GeometryData
                {
                    GeometryKind = "line",
                    X1 = X1,
                    Y1 = Y1,
                    X2 = X2,
                    Y2 = Y2,
                    X = X,
                    Y = Y,
                    Length = Distance(X1, Y1, X2, Y2),
                    Angle = Math.Atan2(Y2 - Y1, X2 - X1) * 180 / Math.PI,
                    Count = 1,
                    Points = new[] { new PointData(X1, Y1), new PointData(X2, Y2) }
                };
            }

            return new GeometryData
            {
                GeometryKind = "point",
                X = X,
                Y = Y,
                Count = 1,
                Points = new[] { new PointData(X, Y) }
            };
        }

        private static GeometryValue? ParseJson(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            try
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;

                if (root.ValueKind == JsonValueKind.Array)
                {
                    var first = root.EnumerateArray().FirstOrDefault();
                    if (first.ValueKind != JsonValueKind.Object)
                    {
                        return null;
                    }

                    root = first;
                }

                if (root.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                var x1 = Read(root, "x1", "X1");
                var y1 = Read(root, "y1", "Y1");
                var x2 = Read(root, "x2", "X2");
                var y2 = Read(root, "y2", "Y2");

                if (x1.HasValue && y1.HasValue && x2.HasValue && y2.HasValue)
                {
                    return new GeometryValue
                    {
                        Kind = GeometryKind.Line,
                        X1 = x1.Value,
                        Y1 = y1.Value,
                        X2 = x2.Value,
                        Y2 = y2.Value,
                        X = (x1.Value + x2.Value) / 2,
                        Y = (y1.Value + y2.Value) / 2
                    };
                }

                var cx = Read(root, "cx", "centerX", "x");
                var cy = Read(root, "cy", "centerY", "y");
                var radius = Read(root, "r", "radius", "Radius");

                if (cx.HasValue && cy.HasValue)
                {
                    return new GeometryValue
                    {
                        Kind = radius.HasValue ? GeometryKind.Circle : GeometryKind.Point,
                        X = cx.Value,
                        Y = cy.Value,
                        Radius = radius ?? 0
                    };
                }

                return null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static double? Read(JsonElement root, params string[] names)
        {
            foreach (var name in names)
            {
                if (!root.TryGetProperty(name, out var element))
                {
                    continue;
                }

                if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var number))
                {
                    return number;
                }

                if (element.ValueKind == JsonValueKind.String
                    && double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                {
                    return number;
                }
            }

            return null;
        }
    }
}