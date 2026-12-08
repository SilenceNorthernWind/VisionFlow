using System.Globalization;
using System.Text.Json;
using OpenCvSharp;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>模板特征点：位置 + 归一化梯度方向 + 权重（梯度强度）。</summary>
public sealed class ContourFeaturePoint
{
    public double X { get; set; }

    public double Y { get; set; }

    public double DX { get; set; }

    public double DY { get; set; }

    public double Weight { get; set; } = 1;
}

/// <summary>特征点掩膜区域，坐标相对模板裁剪图左上角。</summary>
public sealed class MaskRegion
{
    public string Type { get; set; } = "rect";

    public double X { get; set; }

    public double Y { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public double Radius { get; set; }

    /// <summary>多边形顶点：[[x,y],[x,y],...]。</summary>
    public List<List<double>>? Points { get; set; }

    public bool Contains(double x, double y)
    {
        switch ((Type ?? "rect").Trim().ToLowerInvariant())
        {
            case "circle":
                return (x - X) * (x - X) + (y - Y) * (y - Y) <= Radius * Radius;

            case "polygon":
                return Points is { Count: >= 3 } && ContainsPolygon(x, y, Points);

            default:
                return x >= X && x <= X + Width && y >= Y && y <= Y + Height;
        }
    }

    private static bool ContainsPolygon(double x, double y, IReadOnlyList<List<double>> points)
    {
        var inside = false;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
        {
            var pi = points[i];
            var pj = points[j];
            if (pi.Count < 2 || pj.Count < 2) continue;

            var intersects = (pi[1] > y) != (pj[1] > y)
                             && x < (pj[0] - pi[0]) * (y - pi[1]) / (pj[1] - pi[1] + 1e-12) + pi[0];
            if (intersects)
            {
                inside = !inside;
            }
        }

        return inside;
    }
}

/// <summary>模板学习参数：自动模式使用自适应阈值，手动模式使用用户给定值。</summary>
public sealed class ContourLearnOptions
{
    public bool Automatic { get; set; } = true;

    public double ContrastThreshold { get; set; } = 60;

    public int MinChainLength { get; set; } = 12;

    public double Spacing { get; set; } = 4;

    public int MaxFeatures { get; set; } = 80;

    public List<MaskRegion> Masks { get; set; } = new();
}

/// <summary>轮廓匹配的特征点模板，随模板图片保存为 .features.json 旁车文件。</summary>
public sealed class ContourFeatureTemplate
{
    public int Version { get; set; } = 1;

    public int Width { get; set; }

    public int Height { get; set; }

    public double ReferenceX { get; set; }

    public double ReferenceY { get; set; }

    public bool Automatic { get; set; } = true;

    public double ContrastThreshold { get; set; } = 60;

    public int MinChainLength { get; set; } = 12;

    public double Spacing { get; set; } = 4;

    public int MaxFeatures { get; set; } = 80;

    public List<ContourFeaturePoint> Points { get; set; } = new();

    public List<MaskRegion> Masks { get; set; } = new();

    public static string SidecarPath(string templatePath) => templatePath + ".features.json";

    public static string MaskPath(string templatePath) => templatePath + ".mask.png";

    public static string PreviewPath(string templatePath) => templatePath + ".features.png";

    public static ContourFeatureTemplate? Load(string templatePath)
    {
        try
        {
            var path = SidecarPath(templatePath);
            if (!File.Exists(path))
            {
                return null;
            }

            var template = JsonSerializer.Deserialize<ContourFeatureTemplate>(File.ReadAllText(path));
            return template?.Points.Count > 0 ? template : null;
        }
        catch
        {
            return null;
        }
    }

    public void Save(string templatePath)
    {
        var directory = Path.GetDirectoryName(templatePath);
        if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(
            SidecarPath(templatePath),
            JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}

/// <summary>
/// 特征点模板学习器：Canny + 轮廓链长过滤 + 梯度方向采样，支持自动/手动阈值与掩膜屏蔽。
/// </summary>
public static class ContourTemplateLearner
{
    public static ContourFeatureTemplate Learn(Mat source, Rect roi, ContourLearnOptions options)
    {
        var rect = Clamp(roi, source.Width, source.Height);
        using var crop = new Mat(source, rect).Clone();
        using var gray = ToGray(crop);

        var threshold = options.Automatic ? AutoThreshold(gray) : Math.Max(5, options.ContrastThreshold);
        var spacing = Math.Max(1, options.Spacing);
        var minChain = Math.Max(3, options.MinChainLength);
        var maxFeatures = Math.Max(8, options.MaxFeatures);

        ContourFeatureTemplate? template = null;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            template = Build(gray, crop.Size(), threshold, minChain, spacing, maxFeatures, options);
            if (template.Points.Count >= 8)
            {
                break;
            }

            // 特征太少时逐级放宽阈值与间距，保证小模板也能得到稳定特征。
            threshold *= 0.65;
            spacing = Math.Max(1, spacing * 0.6);
        }

        template ??= Build(gray, crop.Size(), threshold, minChain, spacing, maxFeatures, options);
        template.Width = crop.Width;
        template.Height = crop.Height;
        template.ReferenceX = crop.Width / 2d;
        template.ReferenceY = crop.Height / 2d;
        template.Automatic = options.Automatic;
        template.ContrastThreshold = threshold;
        template.MinChainLength = minChain;
        template.Spacing = spacing;
        template.MaxFeatures = maxFeatures;
        template.Masks = options.Masks;
        return template;
    }

    /// <summary>在模板裁剪图上绘制特征点与掩膜，便于用户确认学习效果。</summary>
    public static Mat Draw(Mat source, Rect roi, ContourFeatureTemplate template)
    {
        var rect = Clamp(roi, source.Width, source.Height);
        using var crop = new Mat(source, rect).Clone();
        var canvas = crop.Channels() == 3 ? crop.Clone() : new Mat();
        if (canvas.Empty())
        {
            OpenCvSharp.Cv2.CvtColor(crop, canvas, ColorConversionCodes.GRAY2BGR);
        }

        // 掩膜半透明红色。
        foreach (var mask in template.Masks)
        {
            DrawMask(canvas, mask);
        }

        foreach (var point in template.Points)
        {
            var center = new Point((int)Math.Round(point.X), (int)Math.Round(point.Y));
            OpenCvSharp.Cv2.Circle(canvas, center, 2, new Scalar(80, 230, 120), -1, LineTypes.AntiAlias);
            var tip = new Point(
                (int)Math.Round(point.X + point.DX * 5),
                (int)Math.Round(point.Y + point.DY * 5));
            OpenCvSharp.Cv2.Line(canvas, center, tip, new Scalar(0, 220, 255), 1, LineTypes.AntiAlias);
        }

        OpenCvSharp.Cv2.PutText(
            canvas,
            $"features {template.Points.Count}  thr {template.ContrastThreshold:0.#}",
            new Point(4, Math.Max(14, canvas.Height - 6)),
            HersheyFonts.HersheyPlain, 0.6, new Scalar(230, 240, 255), 1, LineTypes.AntiAlias);

        return canvas;
    }

    /// <summary>保存模板图、特征旁车文件、掩膜图与特征点标注图。</summary>
    public static Mat Save(Mat source, Rect roi, ContourFeatureTemplate template, string templatePath)
    {
        var rect = Clamp(roi, source.Width, source.Height);
        using var crop = new Mat(source, rect).Clone();

        var directory = Path.GetDirectoryName(templatePath);
        if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        OpenCvSharp.Cv2.ImWrite(templatePath, crop);
        template.Save(templatePath);

        using (var mask = BuildMask(crop.Size(), template.Masks))
        {
            OpenCvSharp.Cv2.ImWrite(ContourFeatureTemplate.MaskPath(templatePath), mask);
        }

        var annotated = Draw(source, rect, template);
        OpenCvSharp.Cv2.ImWrite(ContourFeatureTemplate.PreviewPath(templatePath), annotated);
        return annotated;
    }

    /// <summary>在运行时把模板特征点变换到搜索图坐标（用于绘制并做特征方向评分）。</summary>
    public static List<Point2d> TransformPoints(
        ContourFeatureTemplate template,
        double angleDegrees,
        double scale,
        Point2d variantCenter,
        IReadOnlyList<ContourFeaturePoint>? points = null)
    {
        var radians = angleDegrees * Math.PI / 180d;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var cx = template.Width / 2d;
        var cy = template.Height / 2d;

        var result = new List<Point2d>(template.Points.Count);
        foreach (var point in points ?? template.Points)
        {
            var dx = (point.X - cx) * scale;
            var dy = (point.Y - cy) * scale;
            result.Add(new Point2d(
                variantCenter.X + dx * cos - dy * sin,
                variantCenter.Y + dx * sin + dy * cos));
        }

        return result;
    }

    /// <summary>
    /// 用模板特征点在搜索图的梯度方向上打分。返回 0~1，越大越匹配。
    /// </summary>
    public static double ScoreFeatures(
        Mat gray,
        ContourFeatureTemplate template,
        double angleDegrees,
        double scale,
        Point2d variantCenter)
    {
        if (template.Points.Count == 0 || gray.Empty())
        {
            return 0;
        }

        using var gx = new Mat();
        using var gy = new Mat();
        OpenCvSharp.Cv2.Sobel(gray, gx, MatType.CV_32F, 1, 0, 3);
        OpenCvSharp.Cv2.Sobel(gray, gy, MatType.CV_32F, 0, 1, 3);

        var radians = angleDegrees * Math.PI / 180d;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var cx = template.Width / 2d;
        var cy = template.Height / 2d;
        var total = 0d;
        var weight = 0d;

        foreach (var point in template.Points)
        {
            var dx = (point.X - cx) * scale;
            var dy = (point.Y - cy) * scale;
            var x = variantCenter.X + dx * cos - dy * sin;
            var y = variantCenter.Y + dx * sin + dy * cos;

            var ix = (int)Math.Round(x);
            var iy = (int)Math.Round(y);
            if (ix <= 0 || iy <= 0 || ix >= gray.Width - 1 || iy >= gray.Height - 1)
            {
                continue;
            }

            var tx = point.DX * cos - point.DY * sin;
            var ty = point.DX * sin + point.DY * cos;
            var sx = gx.At<float>(iy, ix);
            var sy = gy.At<float>(iy, ix);
            var magnitude = Math.Sqrt(sx * sx + sy * sy);
            if (magnitude < 1e-4)
            {
                continue;
            }

            sx /= (float)magnitude;
            sy /= (float)magnitude;
            var alignment = Math.Abs(tx * sx + ty * sy);
            total += alignment * point.Weight;
            weight += point.Weight;
        }

        return weight <= 1e-6 ? 0 : Math.Clamp(total / weight, 0, 1);
    }

    private static ContourFeatureTemplate Build(
        Mat gray,
        Size size,
        double threshold,
        int minChainLength,
        double spacing,
        int maxFeatures,
        ContourLearnOptions options)
    {
        var low = Math.Max(5, threshold * 0.5);
        var high = Math.Max(low + 5, threshold);

        using var blurred = new Mat();
        OpenCvSharp.Cv2.GaussianBlur(gray, blurred, new Size(3, 3), 0);
        using var edges = new Mat();
        OpenCvSharp.Cv2.Canny(blurred, edges, low, high);

        using var gx = new Mat();
        using var gy = new Mat();
        OpenCvSharp.Cv2.Sobel(blurred, gx, MatType.CV_32F, 1, 0, 3);
        OpenCvSharp.Cv2.Sobel(blurred, gy, MatType.CV_32F, 0, 1, 3);

        OpenCvSharp.Cv2.FindContours(edges, out var contours, out _,
            RetrievalModes.List, ContourApproximationModes.ApproxNone);

        var points = new List<ContourFeaturePoint>();

        foreach (var contour in contours)
        {
            if (contour.Length < minChainLength)
            {
                continue;
            }

            var carry = spacing;
            for (var i = 0; i < contour.Length; i++)
            {
                var current = contour[i];
                if (i > 0)
                {
                    var previous = contour[i - 1];
                    carry += Math.Sqrt(
                        (current.X - previous.X) * (current.X - previous.X)
                        + (current.Y - previous.Y) * (current.Y - previous.Y));
                }

                if (carry < spacing)
                {
                    continue;
                }

                carry = 0;

                var x = current.X;
                var y = current.Y;
                if (x <= 0 || y <= 0 || x >= size.Width - 1 || y >= size.Height - 1)
                {
                    continue;
                }

                if (options.Masks.Any(mask => mask.Contains(x, y)))
                {
                    continue;
                }

                var sx = gx.At<float>(y, x);
                var sy = gy.At<float>(y, x);
                var magnitude = Math.Sqrt(sx * sx + sy * sy);

                double dx;
                double dy;
                if (magnitude > 1e-4)
                {
                    dx = sx / magnitude;
                    dy = sy / magnitude;
                }
                else if (contour.Length > 1)
                {
                    var next = contour[(i + 1) % contour.Length];
                    var tx = next.X - current.X;
                    var ty = next.Y - current.Y;
                    var length = Math.Sqrt(tx * tx + ty * ty) + 1e-9;
                    dx = -ty / length;
                    dy = tx / length;
                }
                else
                {
                    continue;
                }

                points.Add(new ContourFeaturePoint
                {
                    X = x,
                    Y = y,
                    DX = dx,
                    DY = dy,
                    Weight = Math.Max(0.2, magnitude)
                });
            }
        }

        if (points.Count > maxFeatures)
        {
            points = points
                .OrderByDescending(p => p.Weight)
                .Take(maxFeatures)
                .ToList();
        }

        // 空间均匀化：避免特征全部堆在对比度最高的一小段。
        var filtered = new List<ContourFeaturePoint>();
        var cell = Math.Max(3, Math.Min(size.Width, size.Height) / 16d);
        var occupied = new HashSet<(int, int)>();
        foreach (var point in points.OrderByDescending(p => p.Weight))
        {
            var key = ((int)(point.X / cell), (int)(point.Y / cell));
            if (occupied.Add(key) || filtered.Count < maxFeatures / 2)
            {
                filtered.Add(point);
            }

            if (filtered.Count >= maxFeatures)
            {
                break;
            }
        }

        return new ContourFeatureTemplate { Points = filtered };
    }

    private static double AutoThreshold(Mat gray)
    {
        using var otsu = new Mat();
        var value = OpenCvSharp.Cv2.Threshold(gray, otsu, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        return Math.Clamp(value * 0.6, 20, 200);
    }

    private static Mat ToGray(Mat source)
    {
        if (source.Channels() == 1)
        {
            return source.Clone();
        }

        var gray = new Mat();
        OpenCvSharp.Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    private static Mat BuildMask(Size size, IReadOnlyList<MaskRegion> masks)
    {
        var mask = new Mat(size, MatType.CV_8UC1, Scalar.Black);
        foreach (var region in masks)
        {
            switch ((region.Type ?? "rect").Trim().ToLowerInvariant())
            {
                case "circle":
                    OpenCvSharp.Cv2.Circle(mask,
                        new Point((int)region.X, (int)region.Y),
                        (int)region.Radius, Scalar.White, -1);
                    break;

                case "polygon" when region.Points is { Count: >= 3 }:
                    var polygon = region.Points
                        .Where(p => p.Count >= 2)
                        .Select(p => new Point((int)p[0], (int)p[1]))
                        .ToArray();
                    OpenCvSharp.Cv2.FillPoly(mask, new[] { polygon }, Scalar.White);
                    break;

                default:
                    OpenCvSharp.Cv2.Rectangle(mask,
                        new Rect((int)region.X, (int)region.Y, (int)region.Width, (int)region.Height),
                        Scalar.White, -1);
                    break;
            }
        }

        return mask;
    }

    private static void DrawMask(Mat canvas, MaskRegion region)
    {
        var color = new Scalar(0, 0, 220);
        switch ((region.Type ?? "rect").Trim().ToLowerInvariant())
        {
            case "circle":
                OpenCvSharp.Cv2.Circle(canvas, new Point((int)region.X, (int)region.Y),
                    (int)region.Radius, color, 1, LineTypes.AntiAlias);
                break;

            case "polygon" when region.Points is { Count: >= 3 }:
                var polygon = region.Points
                    .Where(p => p.Count >= 2)
                    .Select(p => new Point((int)p[0], (int)p[1]))
                    .ToArray();
                OpenCvSharp.Cv2.Polylines(canvas, new[] { polygon }, true, color, 1, LineTypes.AntiAlias);
                break;

            default:
                OpenCvSharp.Cv2.Rectangle(canvas,
                    new Rect((int)region.X, (int)region.Y, (int)region.Width, (int)region.Height),
                    color, 1, LineTypes.AntiAlias);
                break;
        }

        OpenCvSharp.Cv2.PutText(canvas, "mask", new Point((int)region.X + 2, (int)region.Y + 12),
            HersheyFonts.HersheyPlain, 0.5, color, 1, LineTypes.AntiAlias);
    }

    private static Rect Clamp(Rect rect, int width, int height)
    {
        var x = Math.Clamp(rect.X, 0, Math.Max(0, width - 1));
        var y = Math.Clamp(rect.Y, 0, Math.Max(0, height - 1));
        var w = Math.Clamp(rect.Width, 1, Math.Max(1, width - x));
        var h = Math.Clamp(rect.Height, 1, Math.Max(1, height - y));
        return new Rect(x, y, w, h);
    }

    /// <summary>解析掩膜参数 JSON；空字符串返回空列表。</summary>
    public static List<MaskRegion> ParseMasks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<MaskRegion>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<MaskRegion>>(json) ?? new List<MaskRegion>();
        }
        catch (JsonException)
        {
            return new List<MaskRegion>();
        }
    }

    public static string FormatMasks(IEnumerable<MaskRegion> masks)
        => JsonSerializer.Serialize(masks.ToList(), new JsonSerializerOptions { WriteIndented = false });
}
