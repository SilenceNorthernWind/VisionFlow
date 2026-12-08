using OpenCvSharp;

namespace VisionFlow.Algorithms.Annotation;

/// <summary>
/// 标注几何工具：掩码 → 多边形、多边形 → 掩码、笔刷绘制、面积与包围盒。
/// 所有坐标均为原图像素坐标，导出阶段才归一化，避免精度在中间环节丢失。
/// </summary>
public static class MaskGeometry
{
    /// <summary>鞋带公式计算多边形面积（绝对值，像素²）。</summary>
    public static double PolygonArea(IReadOnlyList<AnnotationPoint> points)
    {
        if (points.Count < 3) return 0;

        var sum = 0d;
        for (var i = 0; i < points.Count; i++)
        {
            var current = points[i];
            var next = points[(i + 1) % points.Count];
            sum += current.X * next.Y - next.X * current.Y;
        }

        return Math.Abs(sum) * 0.5;
    }

    /// <summary>多边形外接矩形。RF-DETR / 检测训练用的 bbox 统一由此生成，避免使用 SAM 原框导致框歪。</summary>
    public static AnnotationBounds PolygonBounds(IReadOnlyList<AnnotationPoint> points)
    {
        if (points.Count == 0) return new AnnotationBounds();

        var minX = double.MaxValue;
        var minY = double.MaxValue;
        var maxX = double.MinValue;
        var maxY = double.MinValue;

        foreach (var point in points)
        {
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }

        return new AnnotationBounds(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    public static List<AnnotationPoint> RectanglePolygon(Rect rect)
        => new()
        {
            new AnnotationPoint(rect.X, rect.Y),
            new AnnotationPoint(rect.X + rect.Width, rect.Y),
            new AnnotationPoint(rect.X + rect.Width, rect.Y + rect.Height),
            new AnnotationPoint(rect.X, rect.Y + rect.Height)
        };

    /// <summary>把多边形限制在图像范围内。</summary>
    public static List<AnnotationPoint> ClampToImage(IReadOnlyList<AnnotationPoint> points, int width, int height)
    {
        var maxX = Math.Max(0, width - 1);
        var maxY = Math.Max(0, height - 1);
        return points
            .Select(point => new AnnotationPoint(
                Math.Clamp(point.X, 0, maxX),
                Math.Clamp(point.Y, 0, maxY)))
            .ToList();
    }

    /// <summary>把二值掩码中最显著的外轮廓转成多边形，供类别继承与导出使用。</summary>
    public static List<AnnotationPoint> MaskToPolygon(Mat mask, int maxPoints = 256, double epsilonRatio = 0.002)
    {
        var polygons = MaskToPolygons(mask, maxCount: 1, minArea: 1, maxPoints, epsilonRatio);
        return polygons.Count > 0 ? polygons[0] : new List<AnnotationPoint>();
    }

    /// <summary>提取掩码的外轮廓多边形，按面积从大到小排序。</summary>
    public static List<List<AnnotationPoint>> MaskToPolygons(
        Mat mask,
        int maxCount = 8,
        double minArea = 16,
        int maxPoints = 256,
        double epsilonRatio = 0.002)
    {
        var result = new List<List<AnnotationPoint>>();
        if (mask.Empty()) return result;

        using var gray = ToGray(mask);
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 127, 255, ThresholdTypes.Binary);

        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0) return result;

        var ordered = contours
            .Select(contour => (Contour: contour, Area: Math.Abs(Cv2.ContourArea(contour))))
            .Where(item => item.Area >= minArea)
            .OrderByDescending(item => item.Area)
            .Take(Math.Max(1, maxCount));

        foreach (var (contour, _) in ordered)
        {
            var polygon = Approximate(contour, maxPoints, epsilonRatio);
            if (polygon.Count >= 3) result.Add(polygon);
        }

        return result;
    }

    /// <summary>把多边形填充到掩码上（255）。</summary>
    public static void FillPolygon(Mat mask, IReadOnlyList<AnnotationPoint> polygon, byte value = 255)
    {
        if (polygon.Count < 3 || mask.Empty()) return;

        var points = polygon
            .Select(point => new Point((int)Math.Round(point.X), (int)Math.Round(point.Y)))
            .ToArray();

        Cv2.FillPoly(mask, new[] { points }, new Scalar(value), LineTypes.Link8);
    }

    /// <summary>由多边形生成 8UC1 掩码，调用方负责释放。</summary>
    public static Mat PolygonToMask(IReadOnlyList<AnnotationPoint> polygon, int width, int height)
    {
        var mask = new Mat(Math.Max(1, height), Math.Max(1, width), MatType.CV_8UC1, Scalar.Black);
        FillPolygon(mask, polygon);
        return mask;
    }

    /// <summary>
    /// 在掩码上绘制一笔：把相邻采样点连成带宽度的线段，erase 时擦除。
    /// </summary>
    public static void PaintStroke(Mat mask, IReadOnlyList<AnnotationPoint> points, int radius, bool erase)
    {
        if (mask.Empty() || points.Count == 0) return;

        var value = erase ? Scalar.Black : Scalar.White;
        var thickness = Math.Max(1, radius * 2);
        var safeRadius = Math.Max(1, radius);

        for (var i = 0; i < points.Count; i++)
        {
            var current = ToPoint(points[i]);
            Cv2.Circle(mask, current, safeRadius, value, -1, LineTypes.Link8);
            if (i > 0)
            {
                Cv2.Line(mask, ToPoint(points[i - 1]), current, value, thickness, LineTypes.Link8);
            }
        }
    }

    /// <summary>射线法判断点是否落在多边形内，供画布点选目标。</summary>
    public static bool ContainsPoint(IReadOnlyList<AnnotationPoint> polygon, double x, double y)
    {
        if (polygon.Count < 3) return false;

        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var pi = polygon[i];
            var pj = polygon[j];

            if ((pi.Y > y) != (pj.Y > y))
            {
                var crossX = (pj.X - pi.X) * (y - pi.Y) / (pj.Y - pi.Y) + pi.X;
                if (x < crossX) inside = !inside;
            }
        }

        return inside;
    }

    /// <summary>用于界面预览的紧凑多边形取值，超出 maxPoints 时等距抽稀。</summary>
    public static List<AnnotationPoint> Downsample(IReadOnlyList<AnnotationPoint> points, int maxPoints)
    {
        if (points.Count <= maxPoints || maxPoints < 3) return points.Select(p => p.Clone()).ToList();

        var step = points.Count / (double)maxPoints;
        var result = new List<AnnotationPoint>(maxPoints);
        for (var i = 0; i < maxPoints; i++)
        {
            result.Add(points[(int)Math.Round(i * step)].Clone());
        }

        return result;
    }

    private static List<AnnotationPoint> Approximate(Point[] contour, int maxPoints, double epsilonRatio)
    {
        var perimeter = Cv2.ArcLength(contour, true);
        var ratio = Math.Clamp(epsilonRatio, 0.0001, 0.1);
        List<AnnotationPoint> best = new();

        // 先按设定精度简化；点数仍过多时逐步放宽容差。
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var approx = Cv2.ApproxPolyDP(contour, Math.Max(0.5, perimeter * ratio), true);
            var points = approx
                .Select(point => new AnnotationPoint(point.X, point.Y))
                .ToList();

            if (points.Count >= 3) best = points;
            if (points.Count <= maxPoints && points.Count >= 3) return points;

            ratio *= 1.6;
        }

        if (best.Count > maxPoints) best = Downsample(best, maxPoints);
        return best;
    }

    private static Mat ToGray(Mat mask)
    {
        if (mask.Channels() == 1) return mask.Clone();

        var gray = new Mat();
        Cv2.CvtColor(mask, gray, mask.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    private static Point ToPoint(AnnotationPoint point)
        => new((int)Math.Round(point.X), (int)Math.Round(point.Y));
}
