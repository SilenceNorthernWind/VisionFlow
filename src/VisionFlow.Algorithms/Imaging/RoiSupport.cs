using System.Globalization;
using OpenCvSharp;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>ROI 形状。矩形直接裁剪；多边形与圆形裁剪包围盒后再用掩膜屏蔽形状外区域。</summary>
public enum RoiShape
{
    Rectangle = 0,
    Polygon = 1,
    Circle = 2
}

/// <summary>
/// ROI 支持：节点在推理/处理前把输入裁剪到 ROI 区域，输出也保持 ROI 尺寸；
/// 需要回写原图坐标的结果（如模板匹配的 X/Y）通过 <see cref="RoiScope.Map(Point)"/> 偏移。
/// </summary>
public static class RoiSupport
{
    public const string EnabledKey = "RoiEnabled";
    public const string ShapeKey = "RoiShape";
    public const string XKey = "RoiX";
    public const string YKey = "RoiY";
    public const string WidthKey = "RoiWidth";
    public const string HeightKey = "RoiHeight";
    public const string PointsKey = "RoiPoints";
    public const string CenterXKey = "RoiCenterX";
    public const string CenterYKey = "RoiCenterY";
    public const string RadiusKey = "RoiRadius";
    public const string InheritPoseKey = "RoiInheritPose";

    public const string RectangleShape = "矩形";
    public const string PolygonShape = "多边形";
    public const string CircleShape = "圆形";

    /// <summary>
    /// 为节点描述符追加一组 ROI 参数。每次调用返回新实例，避免多个节点共享可变对象。
    /// ROI 参数默认从属性面板隐藏，统一在双击节点弹出的绘制窗口中编辑。
    /// </summary>
    public static List<ParameterDefinition> CreateParameterDefinitions()
    {
        var parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Boolean(EnabledKey, "启用 ROI", false,
                "勾选后只处理指定 ROI 区域，输出图像为 ROI 区域。双击节点可直接在图像上绘制。"),
            ParameterDefinition.Choice(ShapeKey,
"ROI 形状",
                new[] { RectangleShape, PolygonShape, CircleShape }, RectangleShape,
                "矩形、多边形或圆形。绘制入口会同步写回形状与坐标。"),
            ParameterDefinition.Integer(XKey, "ROI 左 X", 0, -100_000, 100_000, 1, "px"),
            ParameterDefinition.Integer(YKey, "ROI 上 Y", 0, -100_000, 100_000, 1, "px"),
            ParameterDefinition.Integer(WidthKey, "ROI 宽", 0, 0, 100_000, 1, "px",
                "0 表示不裁剪（等同于整图）。"),
            ParameterDefinition.Integer(HeightKey, "ROI 高", 0, 0, 100_000, 1, "px",
                "0 表示不裁剪（等同于整图）。"),
            ParameterDefinition.Integer(CenterXKey, "圆心 X", 0, -100_000, 100_000, 1, "px",
                "圆形 ROI 使用。"),
            ParameterDefinition.Integer(CenterYKey, "圆心 Y", 0, -100_000, 100_000, 1, "px",
                "圆形 ROI 使用。"),
            ParameterDefinition.Integer(RadiusKey, "圆半径", 0, 0, 100_000, 1, "px",
                "圆形 ROI 使用；0 表示由矩形框内切圆推导。"),
            ParameterDefinition.Multiline(PointsKey, "多边形顶点", "",
                "多边形 ROI 使用，格式 x1,y1;x2,y2;...（图像像素坐标）。")
        };

        foreach (var parameter in parameters)
        {
            parameter.Hidden = true;
        }

        return parameters;
    }

    public static RoiShape ParseShape(string? text)
        => text?.Trim() switch
        {
            PolygonShape => RoiShape.Polygon,
            CircleShape => RoiShape.Circle,
            _ => RoiShape.Rectangle
        };

    public static string ToShapeText(RoiShape shape)
        => shape switch
        {
            RoiShape.Polygon => PolygonShape,
            RoiShape.Circle => CircleShape,
            _ => RectangleShape
        };

    /// <summary>解析 “x1,y1;x2,y2” 形式的顶点串，非法项会被忽略。</summary>
    public static List<Point> ParsePoints(string? text)
    {
        var points = new List<Point>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return points;
        }

        foreach (var pair in text.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            {
                points.Add(new Point((int)Math.Round(x), (int)Math.Round(y)));
            }
        }

        return points;
    }

    public static string FormatPoints(IEnumerable<Point> points)
        => string.Join(";", points.Select(p =>
            $"{p.X.ToString(CultureInfo.InvariantCulture)},{p.Y.ToString(CultureInfo.InvariantCulture)}"));

    /// <summary>读取 ROI 形状并约束在图像范围内；未启用或尺寸非法时返回 Enabled=false 的整图几何。</summary>
    public static RoiGeometry ResolveGeometry(NodeParameters parameters, int imageWidth, int imageHeight)
    {
        var image = new Rect(0, 0, Math.Max(1, imageWidth), Math.Max(1, imageHeight));
        if (!parameters.GetBool(EnabledKey) || imageWidth <= 0 || imageHeight <= 0)
        {
            return new RoiGeometry { Shape = RoiShape.Rectangle, Bounds = image, Enabled = false };
        }

        var box = ReadBox(parameters, imageWidth, imageHeight);
        var shape = ParseShape(parameters.GetString(ShapeKey, RectangleShape));

        if (shape == RoiShape.Circle)
        {
            var centerX = parameters.GetInt(CenterXKey);
            var centerY = parameters.GetInt(CenterYKey);
            var radius = parameters.GetInt(RadiusKey);

            if (radius <= 0 && box is not null)
            {
                centerX = (int)Math.Round(box.Value.X + box.Value.Width / 2d);
                centerY = (int)Math.Round(box.Value.Y + box.Value.Height / 2d);
                radius = Math.Max(1, Math.Min(box.Value.Width, box.Value.Height) / 2);
            }

            if (radius > 0)
            {
                var cx = Math.Clamp(centerX, 0, imageWidth - 1);
                var cy = Math.Clamp(centerY, 0, imageHeight - 1);
                var bounds = ClampToImage(new Rect(cx - radius, cy - radius, radius * 2 + 1, radius * 2 + 1),
                    imageWidth, imageHeight);
                if (bounds is not null)
                {
                    return new RoiGeometry
                    {
                        Shape = RoiShape.Circle,
                        Bounds = bounds.Value,
                        Center = new Point(cx, cy),
                        Radius = radius,
                        Enabled = true
                    };
                }
            }

            return BuildRectangleFallback(parameters, imageWidth, imageHeight);
        }

        if (shape == RoiShape.Polygon)
        {
            var points = ParsePoints(parameters.GetString(PointsKey));
            if (points.Count >= 3)
            {
                var clamped = points
                    .Select(p => new Point(
                        Math.Clamp(p.X, 0, imageWidth - 1),
                        Math.Clamp(p.Y, 0, imageHeight - 1)))
                    .ToList();

                var bounds = BoundsOf(clamped, imageWidth, imageHeight);
                if (bounds is not null)
                {
                    return new RoiGeometry
                    {
                        Shape = RoiShape.Polygon,
                        Bounds = bounds.Value,
                        Points = clamped,
                        Enabled = true
                    };
                }
            }

            if (box is not null)
            {
                var corners = new List<Point>
                {
                    new(box.Value.X, box.Value.Y),
                    new(box.Value.Right, box.Value.Y),
                    new(box.Value.Right, box.Value.Bottom),
                    new(box.Value.X, box.Value.Bottom)
                };

                return new RoiGeometry
                {
                    Shape = RoiShape.Polygon,
                    Bounds = box.Value,
                    Points = corners,
                    Enabled = true
                };
            }
        }

        return BuildRectangleFallback(parameters, imageWidth, imageHeight);
    }

    /// <summary>读取参数并把 ROI 约束在图像范围内；未启用或尺寸非法时返回 null。</summary>
    public static Rect? Resolve(NodeParameters parameters, int imageWidth, int imageHeight)
    {
        var geometry = ResolveGeometry(parameters, imageWidth, imageHeight);
        return geometry.Enabled ? geometry.Bounds : null;
    }

    /// <summary>按节点参数裁剪输入图像；未启用 ROI 时直接复用原 Mat，不额外复制。</summary>
    public static RoiScope Apply(
        NodeParameters parameters,
        Mat source,
        PoseOffset? pose = null)
    {
        var geometry = ResolveGeometry(parameters, source.Width, source.Height);
        if (!geometry.Enabled || geometry.Bounds.Width < 1 || geometry.Bounds.Height < 1)
        {
            return new RoiScope(source, new Rect(0, 0, source.Width, source.Height),
                hasRoi: false, ownsImage: false);
        }

        if (parameters.GetBool(InheritPoseKey, true) && pose is not null && !pose.IsIdentity)
        {
            geometry = Transform(geometry, pose.WithReference(
                geometry.Shape == RoiShape.Circle
                    ? geometry.Center.X
                    : geometry.Bounds.X + geometry.Bounds.Width / 2d,
                geometry.Shape == RoiShape.Circle
                    ? geometry.Center.Y
                    : geometry.Bounds.Y + geometry.Bounds.Height / 2d), source.Width, source.Height);
        }

        var bounds = ClampToImage(geometry.Bounds, source.Width, source.Height)
                     ?? new Rect(0, 0, source.Width, source.Height);

        var crop = new Mat(source, bounds).Clone();

        RoiScope scope;
        if (geometry.Shape == RoiShape.Rectangle)
        {
            scope = new RoiScope(crop, bounds, hasRoi: true, ownsImage: true);
        }
        else
        {
            Mat? mask = null;
            try
            {
                mask = BuildMask(geometry, bounds);
                if (mask is not null && mask.Empty())
                {
                    mask.Dispose();
                    mask = null;
                }

                if (mask is not null)
                {
                    using var inverse = new Mat();
                    Cv2.BitwiseNot(mask, inverse);
                    crop.SetTo(Scalar.All(0), inverse);
                }

                scope = new RoiScope(crop, bounds, hasRoi: true, ownsImage: true, geometry.Shape, mask);
            }
            catch
            {
                mask?.Dispose();
                crop.Dispose();
                throw;
            }
        }

        return scope;
    }

    /// <summary>在图像上绘制 ROI 边框（仅用于预览或结果标注）。</summary>
    public static void DrawOutline(Mat image, Rect rect, Scalar? color = null)
    {
        if (image.Empty())
        {
            return;
        }

        var border = color ?? new Scalar(60, 220, 255);
        Cv2.Rectangle(image, rect, border, 2, LineTypes.AntiAlias);
    }

    /// <summary>按形状在图像上绘制 ROI 轮廓（多边形/圆形会画实际边界）。</summary>
    public static void DrawOutline(Mat image, RoiGeometry geometry, Scalar? color = null)
    {
        if (image.Empty() || !geometry.Enabled)
        {
            return;
        }

        var border = color ?? new Scalar(60, 220, 255);
        switch (geometry.Shape)
        {
            case RoiShape.Circle:
                Cv2.Circle(image, geometry.Center, geometry.Radius, border, 2, LineTypes.AntiAlias);
                break;
            case RoiShape.Polygon when geometry.Points.Count >= 3:
                Cv2.Polylines(image, new[] { geometry.Points.ToArray() }, true, border, 2, LineTypes.AntiAlias);
                break;
            default:
                Cv2.Rectangle(image, geometry.Bounds, border, 2, LineTypes.AntiAlias);
                break;
        }
    }

    private static Rect? ReadBox(NodeParameters parameters, int imageWidth, int imageHeight)
    {
        var width = parameters.GetInt(WidthKey);
        var height = parameters.GetInt(HeightKey);
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var x = Math.Clamp(parameters.GetInt(XKey), 0, imageWidth - 1);
        var y = Math.Clamp(parameters.GetInt(YKey), 0, imageHeight - 1);
        width = Math.Clamp(width, 1, imageWidth - x);
        height = Math.Clamp(height, 1, imageHeight - y);

        return new Rect(x, y, width, height);
    }

    private static RoiGeometry BuildRectangleFallback(NodeParameters parameters, int imageWidth, int imageHeight)
    {
        var box = ReadBox(parameters, imageWidth, imageHeight);
        return box is null
            ? new RoiGeometry
            {
                Shape = RoiShape.Rectangle,
                Bounds = new Rect(0, 0, imageWidth, imageHeight),
                Enabled = false
            }
            : new RoiGeometry
            {
                Shape = RoiShape.Rectangle,
                Bounds = box.Value,
                Points = new List<Point>
                {
                    new(box.Value.X, box.Value.Y),
                    new(box.Value.Right, box.Value.Y),
                    new(box.Value.Right, box.Value.Bottom),
                    new(box.Value.X, box.Value.Bottom)
                },
                Enabled = true
            };
    }

    private static RoiGeometry Transform(RoiGeometry geometry, PoseOffset pose, int imageWidth, int imageHeight)
    {
        switch (geometry.Shape)
        {
            case RoiShape.Circle:
            {
                var center = pose.Transform(geometry.Center, imageWidth, imageHeight);
                var cx = Math.Clamp(center.X, 0, imageWidth - 1);
                var cy = Math.Clamp(center.Y, 0, imageHeight - 1);
                var radius = Math.Max(1, (int)Math.Round(geometry.Radius * Math.Abs(pose.Scale)));
                var bounds = ClampToImage(new Rect(cx - radius, cy - radius, radius * 2 + 1, radius * 2 + 1),
                    imageWidth, imageHeight);
                return new RoiGeometry
                {
                    Shape = RoiShape.Circle,
                    Bounds = bounds ?? geometry.Bounds,
                    Center = new Point(cx, cy),
                    Radius = radius,
                    Enabled = true
                };
            }
            case RoiShape.Polygon when geometry.Points.Count >= 3:
            {
                var points = geometry.Points
                    .Select(p => pose.Transform(p, imageWidth, imageHeight))
                    .Select(p => new Point(
                        Math.Clamp(p.X, 0, imageWidth - 1),
                        Math.Clamp(p.Y, 0, imageHeight - 1)))
                    .ToList();
                var bounds = BoundsOf(points, imageWidth, imageHeight) ?? geometry.Bounds;
                return new RoiGeometry
                {
                    Shape = RoiShape.Polygon,
                    Bounds = bounds,
                    Points = points,
                    Enabled = true
                };
            }
            default:
                return new RoiGeometry
                {
                    Shape = RoiShape.Rectangle,
                    Bounds = pose.Transform(geometry.Bounds, imageWidth, imageHeight),
                    Enabled = true
                };
        }
    }

    private static Rect? BoundsOf(IReadOnlyList<Point> points, int imageWidth, int imageHeight)
    {
        if (points.Count == 0)
        {
            return null;
        }

        var left = points.Min(p => p.X);
        var top = points.Min(p => p.Y);
        var right = points.Max(p => p.X);
        var bottom = points.Max(p => p.Y);
        return ClampToImage(new Rect(left, top, right - left, bottom - top), imageWidth, imageHeight);
    }

    private static Rect? ClampToImage(Rect rect, int imageWidth, int imageHeight)
    {
        var left = Math.Clamp(rect.X, 0, Math.Max(0, imageWidth - 1));
        var top = Math.Clamp(rect.Y, 0, Math.Max(0, imageHeight - 1));
        var right = Math.Clamp(rect.X + rect.Width, left + 1, imageWidth);
        var bottom = Math.Clamp(rect.Y + rect.Height, top + 1, imageHeight);
        var width = right - left;
        var height = bottom - top;
        return width < 1 || height < 1 ? null : new Rect(left, top, width, height);
    }

    private static Mat? BuildMask(RoiGeometry geometry, Rect bounds)
    {
        if (bounds.Width < 1 || bounds.Height < 1)
        {
            return null;
        }

        var mask = new Mat(bounds.Height, bounds.Width, MatType.CV_8UC1, Scalar.All(0));

        switch (geometry.Shape)
        {
            case RoiShape.Circle:
            {
                var local = new Point(geometry.Center.X - bounds.X, geometry.Center.Y - bounds.Y);
                Cv2.Circle(mask, local, geometry.Radius, Scalar.All(255), -1, LineTypes.AntiAlias);
                break;
            }
            case RoiShape.Polygon when geometry.Points.Count >= 3:
            {
                var local = geometry.Points
                    .Select(p => new Point(p.X - bounds.X, p.Y - bounds.Y))
                    .ToArray();
                Cv2.FillPoly(mask, new[] { local }, Scalar.All(255), LineTypes.AntiAlias);
                break;
            }
            default:
                mask.SetTo(Scalar.All(255));
                break;
        }

        return mask;
    }
}

/// <summary>ROI 的完整几何信息：形状、包围盒、多边形顶点或圆心半径。</summary>
public sealed class RoiGeometry
{
    public RoiShape Shape { get; init; }

    public Rect Bounds { get; init; }

    public bool Enabled { get; init; }

    public List<Point> Points { get; init; } = new();

    public Point Center { get; init; }

    public int Radius { get; init; }
}

/// <summary>一次 ROI 裁剪的结果，负责释放裁剪出来的 Mat 与掩膜。</summary>
public sealed class RoiScope : IDisposable
{
    private readonly bool _ownsImage;
    private readonly Mat? _mask;

    internal RoiScope(
        Mat image,
        Rect rect,
        bool hasRoi,
        bool ownsImage,
        RoiShape shape = RoiShape.Rectangle,
        Mat? mask = null)
    {
        Image = image;
        Rect = rect;
        HasRoi = hasRoi;
        Shape = shape;
        _ownsImage = ownsImage;
        _mask = mask;

        if (mask is not null && !mask.Empty())
        {
            var area = mask.Rows * mask.Cols;
            Coverage = area > 0 ? Cv2.CountNonZero(mask) / (double)area : 1;
        }
    }

    /// <summary>裁剪后的图像；未启用 ROI 时就是原输入。非矩形 ROI 的形状外像素已被置零。</summary>
    public Mat Image { get; }

    /// <summary>ROI 在原图中的包围矩形；未启用时是整图矩形。</summary>
    public Rect Rect { get; }

    public bool HasRoi { get; }

    public RoiShape Shape { get; }

    /// <summary>非矩形 ROI 的形状掩膜（255 为形状内），矩形或未启用时为 null。</summary>
    public Mat? Mask => _mask;

    /// <summary>形状面积占包围盒的比例；矩形为 1。</summary>
    public double Coverage { get; private set; } = 1;

    /// <summary>把 ROI 内的点映射回原图坐标。</summary>
    public Point Map(Point point) => new(point.X + Rect.X, point.Y + Rect.Y);

    /// <summary>把 ROI 内的矩形映射回原图坐标。</summary>
    public Rect Map(Rect rect) => new(rect.X + Rect.X, rect.Y + Rect.Y, rect.Width, rect.Height);

    /// <summary>把 ROI 信息登记为运行指标，便于属性面板核对。</summary>
    public void AddMetrics(IDictionary<string, double> metrics)
    {
        metrics["RoiX"] = Rect.X;
        metrics["RoiY"] = Rect.Y;
        metrics["RoiWidth"] = Rect.Width;
        metrics["RoiHeight"] = Rect.Height;
        metrics["RoiShape"] = (int)Shape;
        metrics["RoiCoverage"] = Coverage;
        metrics["RoiApplied"] = HasRoi ? 1 : 0;
    }

    public void Dispose()
    {
        if (_ownsImage)
        {
            Image.Dispose();
        }

        _mask?.Dispose();
    }
}
