using System.Globalization;
using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 几何特征：覆盖轮廓、直线、圆、椭圆、平行线、多圆与四边形。
/// 通过交互式 ROI 与 Canny 参数限定搜索范围，输出几何结果供下游测量/判定使用。
/// </summary>
[AlgorithmNode("vision.geometry")]
public sealed class GeometryFeatureNode : AlgorithmNodeBase
{
    private static readonly string[] Features =
    {
        "轮廓", "直线", "圆", "椭圆", "平行线", "多圆", "四边形"
    };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.geometry",
        DisplayName = "几何特征",
        Category = "测量",
        Description = "提取轮廓、直线、圆、椭圆、平行线、多圆或四边形，输出中心、尺寸、角度与拟合明细。",
        Icon = "ShapeOutline",
        AccentColor = "#43A047",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Geometry", "几何对象", "Geometry"),
            new("Feature", "特征类型", "Text"),
            new("Count", "特征数量", "Number"),
            new("X", "中心 X", "Number"),
            new("Y", "中心 Y", "Number"),
            new("Width", "宽度", "Number"),
            new("Height", "高度", "Number"),
            new("Radius", "半径", "Number"),
            new("Angle", "角度", "Number"),
            new("Length", "长度", "Number"),
            new("Details", "特征明细", "Text"),
            new("Passed", "是否找到", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Feature", "特征类型", Features, "直线"),
            ParameterDefinition.Number("MinArea", "最小面积", 300, 0, 10_000_000, 10, "px²"),
            ParameterDefinition.Number("CannyLow", "Canny 低阈值", 50, 0, 255, 1),
            ParameterDefinition.Number("CannyHigh", "Canny 高阈值", 150, 0, 255, 1),
            ParameterDefinition.Number("HoughThreshold", "霍夫阈值", 40, 1, 500, 1,
                "用于直线/圆检测，值越小越灵敏。"),
            ParameterDefinition.Number("AngleTolerance", "平行角度容差", 5, 0.1, 45, 0.1, "°"),
            ParameterDefinition.Boolean("Draw", "绘制结果", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var gray = EnsureGray(roi.Image);
        using var blurred = new Mat();
        Cv2.GaussianBlur(gray, blurred, new Size(5, 5), 0);

        var low = Math.Clamp(context.Parameters.GetDouble("CannyLow", 50), 0, 255);
        var high = Math.Max(low + 1, context.Parameters.GetDouble("CannyHigh", 150));
        using var edges = new Mat();
        Cv2.Canny(blurred, edges, low, high);

        var feature = context.Parameters.GetString("Feature", "直线");
        var draw = context.Parameters.GetBool("Draw", true);
        var annotated = EnsureBgr(roi.Image);

        context.Report(0.25);

        var result = feature switch
        {
            "轮廓" => DetectContour(gray, roi, annotated, context, draw),
            "圆" => DetectCircles(blurred, roi, annotated, context, draw, firstOnly: true),
            "多圆" => DetectCircles(blurred, roi, annotated, context, draw, firstOnly: false),
            "椭圆" => DetectEllipse(gray, roi, annotated, context, draw),
            "平行线" => DetectParallelLines(edges, roi, annotated, context, draw),
            "四边形" => DetectQuadrilateral(gray, roi, annotated, context, draw),
            _ => DetectLine(edges, roi, annotated, context, draw)
        };

        context.Report(0.95);

        var metrics = new Dictionary<string, double>
        {
            ["Count"] = result.Count,
            ["X"] = result.X,
            ["Y"] = result.Y,
            ["Width"] = result.Width,
            ["Height"] = result.Height,
            ["Radius"] = result.Radius,
            ["Angle"] = result.Angle,
            ["Length"] = result.Length,
            ["Passed"] = result.Count > 0 ? 1 : 0
        };
        roi.AddMetrics(metrics);

        var payload = Wrap(annotated);
        var geometry = BuildGeometry(feature, result, context);
        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["Geometry"] = geometry,
                ["Feature"] = feature,
                ["Count"] = result.Count,
                ["X"] = result.X,
                ["Y"] = result.Y,
                ["Width"] = result.Width,
                ["Height"] = result.Height,
                ["Radius"] = result.Radius,
                ["Angle"] = result.Angle,
                ["Length"] = result.Length,
                ["Details"] = result.Details,
                ["Passed"] = result.Count > 0 ? 1d : 0d
            },
            payload,
            metrics));
    }

    private static GeometryResult Empty()
        => new() { Count = 0, Details = "[]" };

    /// <summary>
    /// 把检测结果封装为统一的 GeometryData：下游只需连接“几何对象”，
    /// 就能同时拿到中心、尺寸、角度以及线端点/多边形顶点等完整信息。
    /// </summary>
    private static GeometryData BuildGeometry(string feature, GeometryResult result, NodeExecutionContext context)
    {
        var parsed = GeometryData.Parse(result.Details);
        var kind = feature switch
        {
            "直线" => "line",
            "圆" or "多圆" => "circle",
            "椭圆" => "ellipse",
            "轮廓" => "contour",
            "平行线" => "parallel",
            "四边形" => "quadrilateral",
            _ => "point"
        };

        IReadOnlyList<PointData> points;
        if (parsed?.Points is { Count: > 0 } parsedPoints)
        {
            points = parsedPoints;
        }
        else if (result.Count > 0)
        {
            points = new[] { new PointData(result.X, result.Y) };
        }
        else
        {
            points = Array.Empty<PointData>();
        }

        return new GeometryData
        {
            GeometryKind = kind,
            Count = result.Count,
            X = result.X,
            Y = result.Y,
            X1 = parsed?.X1 ?? 0,
            Y1 = parsed?.Y1 ?? 0,
            X2 = parsed?.X2 ?? 0,
            Y2 = parsed?.Y2 ?? 0,
            Width = result.Width,
            Height = result.Height,
            Radius = result.Radius,
            Angle = result.Angle,
            Length = result.Length,
            Points = points,
            Details = result.Details,
            SourceNodeId = context.Node.Id,
            SourceNodeName = context.Node.Name
        };
    }

    private static GeometryResult DetectContour(Mat gray, RoiScope roi, Mat annotated, NodeExecutionContext context, bool draw)
    {
        var minArea = context.Parameters.GetDouble("MinArea", 300);
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        Point[]? best = null;
        var bestArea = 0d;
        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            if (area >= minArea && area > bestArea)
            {
                best = contour;
                bestArea = area;
            }
        }

        if (best is null)
        {
            return Empty();
        }

        var rect = Cv2.MinAreaRect(best);
        var perimeter = Cv2.ArcLength(best, true);
        var center = roi.Map(new Point((int)Math.Round(rect.Center.X), (int)Math.Round(rect.Center.Y)));

        if (draw)
        {
            Cv2.DrawContours(annotated, new[] { best }, -1, new Scalar(80, 230, 120), 2, LineTypes.AntiAlias);
            DrawCross(annotated, rect.Center);
        }

        var details = JsonSerializer.Serialize(new
        {
            kind = "contour",
            area = bestArea,
            perimeter,
            cx = center.X,
            cy = center.Y,
            width = rect.Size.Width,
            height = rect.Size.Height,
            angle = rect.Angle
        });

        return new GeometryResult
        {
            Count = 1,
            X = center.X,
            Y = center.Y,
            Width = rect.Size.Width,
            Height = rect.Size.Height,
            Angle = rect.Angle,
            Length = perimeter,
            Details = details
        };
    }

    private static GeometryResult DetectLine(Mat edges, RoiScope roi, Mat annotated, NodeExecutionContext context, bool draw)
    {
        var threshold = Math.Max(1, context.Parameters.GetInt("HoughThreshold", 40));
        var minLength = Math.Max(20, Math.Min(edges.Width, edges.Height) / 8d);
        var lines = Cv2.HoughLinesP(edges, 1, Math.PI / 180, threshold, minLength);

        if (lines.Length == 0)
        {
            return Empty();
        }

        var best = lines.OrderByDescending(l => Distance(l.P1, l.P2)).First();
        var length = Distance(best.P1, best.P2);
        var angle = Math.Atan2(best.P2.Y - best.P1.Y, best.P2.X - best.P1.X) * 180 / Math.PI;
        var center = roi.Map(new Point((best.P1.X + best.P2.X) / 2, (best.P1.Y + best.P2.Y) / 2));

        if (draw)
        {
            Cv2.Line(annotated, best.P1, best.P2, new Scalar(0, 220, 255), 2, LineTypes.AntiAlias);
            DrawCross(annotated, new Point2f(center.X - roi.Rect.X, center.Y - roi.Rect.Y));
        }

        var details = JsonSerializer.Serialize(new
        {
            kind = "line",
            x1 = best.P1.X,
            y1 = best.P1.Y,
            x2 = best.P2.X,
            y2 = best.P2.Y,
            length,
            angle,
            cx = center.X,
            cy = center.Y
        });

        return new GeometryResult
        {
            Count = 1,
            X = center.X,
            Y = center.Y,
            Angle = angle,
            Length = length,
            Width = length,
            Details = details
        };
    }

    private static GeometryResult DetectParallelLines(Mat edges, RoiScope roi, Mat annotated, NodeExecutionContext context, bool draw)
    {
        var threshold = Math.Max(1, context.Parameters.GetInt("HoughThreshold", 40));
        var minLength = Math.Max(20, Math.Min(edges.Width, edges.Height) / 8d);
        var lines = Cv2.HoughLinesP(edges, 1, Math.PI / 180, threshold, minLength);

        if (lines.Length < 2)
        {
            return Empty();
        }

        var tolerance = context.Parameters.GetDouble("AngleTolerance", 5);
        var candidates = lines
            .Select(l => new
            {
                Line = l,
                Angle = NormalizeAngle(Math.Atan2(l.P2.Y - l.P1.Y, l.P2.X - l.P1.X) * 180 / Math.PI)
            })
            .ToList();

        (LineSegmentPoint A, LineSegmentPoint B, double Angle, double Distance)? best = null;

        for (var i = 0; i < candidates.Count; i++)
        {
            for (var j = i + 1; j < candidates.Count; j++)
            {
                var angleDiff = AngleDifference(candidates[i].Angle, candidates[j].Angle);
                if (angleDiff > tolerance)
                {
                    continue;
                }

                var distance = PointToLineDistance(candidates[j].Line.P1, candidates[i].Line);
                if (distance <= 1)
                {
                    continue;
                }

                if (best is null || distance > best.Value.Distance)
                {
                    best = (candidates[i].Line, candidates[j].Line, candidates[i].Angle, distance);
                }
            }
        }

        if (best is null)
        {
            return Empty();
        }

        var a = best.Value.A;
        var b = best.Value.B;
        var mid = new Point((a.P1.X + b.P2.X) / 2, (a.P1.Y + b.P2.Y) / 2);
        var mapped = roi.Map(mid);

        if (draw)
        {
            Cv2.Line(annotated, a.P1, a.P2, new Scalar(0, 220, 255), 2, LineTypes.AntiAlias);
            Cv2.Line(annotated, b.P1, b.P2, new Scalar(80, 230, 120), 2, LineTypes.AntiAlias);
        }

        var details = JsonSerializer.Serialize(new
        {
            kind = "parallel",
            angle = best.Value.Angle,
            distance = best.Value.Distance,
            first = new { x1 = a.P1.X, y1 = a.P1.Y, x2 = a.P2.X, y2 = a.P2.Y },
            second = new { x1 = b.P1.X, y1 = b.P1.Y, x2 = b.P2.X, y2 = b.P2.Y }
        });

        return new GeometryResult
        {
            Count = 2,
            X = mapped.X,
            Y = mapped.Y,
            Angle = best.Value.Angle,
            Width = best.Value.Distance,
            Length = Math.Max(Distance(a.P1, a.P2), Distance(b.P1, b.P2)),
            Details = details
        };
    }

    private static GeometryResult DetectCircles(Mat blurred, RoiScope roi, Mat annotated, NodeExecutionContext context,
        bool draw, bool firstOnly)
    {
        var minSide = Math.Min(blurred.Width, blurred.Height);
        var param1 = Math.Clamp(context.Parameters.GetDouble("CannyHigh", 150), 1, 255);
        var param2 = Math.Max(1, context.Parameters.GetInt("HoughThreshold", 40));
        var minRadius = Math.Max(4, minSide / 40);
        var maxRadius = Math.Max(minRadius + 1, minSide / 2);

        var circles = Cv2.HoughCircles(blurred, HoughModes.Gradient, 1.2,
            Math.Max(20, minSide / 10), param1, param2, minRadius, maxRadius);

        if (circles.Length == 0)
        {
            return Empty();
        }

        var selected = firstOnly ? new[] { circles.OrderByDescending(c => c.Radius).First() } : circles;
        var mid = selected[0].Center;
        var mapped = roi.Map(new Point((int)Math.Round(mid.X), (int)Math.Round(mid.Y)));

        if (draw)
        {
            foreach (var circle in selected)
            {
                Cv2.Circle(annotated, new Point((int)circle.Center.X, (int)circle.Center.Y), (int)circle.Radius,
                    new Scalar(0, 220, 255), 2, LineTypes.AntiAlias);
                DrawCross(annotated, circle.Center);
            }
        }

        var details = JsonSerializer.Serialize(selected.Select(c => new
        {
            cx = roi.Map(new Point((int)c.Center.X, (int)c.Center.Y)).X,
            cy = roi.Map(new Point((int)c.Center.X, (int)c.Center.Y)).Y,
            r = c.Radius
        }));

        return new GeometryResult
        {
            Count = selected.Length,
            X = mapped.X,
            Y = mapped.Y,
            Radius = selected[0].Radius,
            Width = selected[0].Radius * 2,
            Height = selected[0].Radius * 2,
            Details = details
        };
    }

    private static GeometryResult DetectEllipse(Mat gray, RoiScope roi, Mat annotated, NodeExecutionContext context, bool draw)
    {
        var minArea = context.Parameters.GetDouble("MinArea", 300);
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var best = contours
            .Where(c => c.Length >= 5 && Cv2.ContourArea(c) >= minArea)
            .OrderByDescending(c => Cv2.ContourArea(c))
            .FirstOrDefault();

        if (best is null)
        {
            return Empty();
        }

        var ellipse = Cv2.FitEllipse(best);
        var center = roi.Map(new Point((int)Math.Round(ellipse.Center.X), (int)Math.Round(ellipse.Center.Y)));

        if (draw)
        {
            Cv2.Ellipse(annotated, ellipse, new Scalar(255, 180, 60), 2, LineTypes.AntiAlias);
            DrawCross(annotated, ellipse.Center);
        }

        var details = JsonSerializer.Serialize(new
        {
            kind = "ellipse",
            cx = center.X,
            cy = center.Y,
            width = ellipse.Size.Width,
            height = ellipse.Size.Height,
            angle = ellipse.Angle
        });

        return new GeometryResult
        {
            Count = 1,
            X = center.X,
            Y = center.Y,
            Width = ellipse.Size.Width,
            Height = ellipse.Size.Height,
            Angle = ellipse.Angle,
            Details = details
        };
    }

    private static GeometryResult DetectQuadrilateral(Mat gray, RoiScope roi, Mat annotated, NodeExecutionContext context, bool draw)
    {
        var minArea = context.Parameters.GetDouble("MinArea", 300);
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var candidate = contours
            .Where(c => Cv2.ContourArea(c) >= minArea)
            .OrderByDescending(c => Cv2.ContourArea(c))
            .FirstOrDefault();

        if (candidate is null)
        {
            return Empty();
        }

        Point[]? quad = null;
        for (var factor = 0.02; factor <= 0.12; factor += 0.01)
        {
            var approx = Cv2.ApproxPolyDP(candidate, factor * Cv2.ArcLength(candidate, true), true);
            if (approx.Length == 4)
            {
                quad = approx;
                break;
            }
        }

        if (quad is null)
        {
            var box = Cv2.BoxPoints(Cv2.MinAreaRect(candidate));
            quad = box.Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
        }

        var center = new Point((int)Math.Round(quad.Average(p => p.X)), (int)Math.Round(quad.Average(p => p.Y)));
        var mapped = roi.Map(center);

        if (draw)
        {
            Cv2.Polylines(annotated, new[] { quad }, true, new Scalar(80, 230, 120), 2, LineTypes.AntiAlias);
            DrawCross(annotated, new Point2f(center.X, center.Y));
        }

        var details = JsonSerializer.Serialize(new
        {
            kind = "quadrilateral",
            cx = mapped.X,
            cy = mapped.Y,
            points = quad.Select(p => new { x = roi.Map(p).X, y = roi.Map(p).Y }).ToArray()
        });

        return new GeometryResult
        {
            Count = 1,
            X = mapped.X,
            Y = mapped.Y,
            Width = Distance(quad[0], quad[1]),
            Height = Distance(quad[1], quad[2]),
            Angle = Math.Atan2(quad[1].Y - quad[0].Y, quad[1].X - quad[0].X) * 180 / Math.PI,
            Details = details
        };
    }

    private static void DrawCross(Mat image, Point2f center)
    {
        const int size = 6;
        var point = new Point((int)center.X, (int)center.Y);
        Cv2.Line(image, new Point(point.X - size, point.Y), new Point(point.X + size, point.Y), new Scalar(0, 220, 255), 1);
        Cv2.Line(image, new Point(point.X, point.Y - size), new Point(point.X, point.Y + size), new Scalar(0, 220, 255), 1);
    }

    private static double Distance(Point a, Point b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double NormalizeAngle(double angle)
    {
        while (angle < 0) angle += 180;
        while (angle >= 180) angle -= 180;
        return angle;
    }

    private static double AngleDifference(double a, double b)
    {
        var diff = Math.Abs(a - b) % 180;
        return diff > 90 ? 180 - diff : diff;
    }

    private static double PointToLineDistance(Point point, LineSegmentPoint line)
    {
        var dx = line.P2.X - line.P1.X;
        var dy = line.P2.Y - line.P1.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-6)
        {
            return Distance(point, line.P1);
        }

        return Math.Abs(dy * point.X - dx * point.Y + line.P2.X * line.P1.Y - line.P2.Y * line.P1.X) / length;
    }

    private sealed class GeometryResult
    {
        public int Count { get; set; }

        public double X { get; set; }

        public double Y { get; set; }

        public double Width { get; set; }

        public double Height { get; set; }

        public double Radius { get; set; }

        public double Angle { get; set; }

        public double Length { get; set; }

        public string Details { get; set; } = "[]";
    }
}