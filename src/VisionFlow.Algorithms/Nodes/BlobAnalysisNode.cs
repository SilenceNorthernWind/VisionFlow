using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// Blob 分析：阈值分割 + 形态学去噪后统计连通区域，按面积与圆度过滤，
/// 输出数量、面积、中心与包围框，可用于颗粒计数、瑕疵统计和位置定位。
/// </summary>
[AlgorithmNode("vision.blob")]
public sealed class BlobAnalysisNode : AlgorithmNodeBase
{
    private sealed record Blob(Rect Rect, Point2f Center, double Area, double Circularity);

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.blob",
        DisplayName = "Blob 分析",
        Category = "定位",
        Description = "阈值分割后统计连通区域，按面积/圆度过滤，输出数量、中心、面积与标注图。",
        Icon = "Blur",
        AccentColor = "#43A047",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Mask", "二值掩码", "Image"),
            new("BlobData", "Blob 对象", "BlobData"),
            new("Count", "数量", "Number"),
            new("TotalArea", "总面积", "Number"),
            new("MaxArea", "最大面积", "Number"),
            new("Centers", "中心明细", "Text"),
            new("Passed", "是否合格", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("ThresholdMode", "阈值模式", new[] { "Otsu", "Binary", "Adaptive" }, "Otsu"),
            ParameterDefinition.Number("Threshold", "阈值", 120, 0, 255, 1),
            ParameterDefinition.Boolean("Invert", "反转前景", false),
            ParameterDefinition.Integer("MinArea", "最小面积", 40, 0, 10_000_000, 10, "px²"),
            ParameterDefinition.Integer("MaxArea", "最大面积", 10_000_000, 0, 100_000_000, 100, "px²"),
            ParameterDefinition.Number("MinCircularity", "最小圆度", 0, 0, 1, 0.01, null, "4πA/P²，1 为正圆。"),
            ParameterDefinition.Integer("OpenKernel", "开运算核", 0, 0, 31, 1, "px", "0 表示不做开运算。"),
            ParameterDefinition.Integer("MinCount", "数量下限", 0, 0, 100000, 1),
            ParameterDefinition.Integer("MaxCount", "数量上限", 100000, 0, 100000, 1),
            ParameterDefinition.Boolean("Draw", "绘制结果", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var gray = EnsureGray(roi.Image);
        using var mask = new Mat();

        var mode = context.Parameters.GetString("ThresholdMode", "Otsu");
        var invert = context.Parameters.GetBool("Invert");
        if (string.Equals(mode, "Adaptive", StringComparison.OrdinalIgnoreCase))
        {
            Cv2.AdaptiveThreshold(gray, mask, 255, AdaptiveThresholdTypes.GaussianC,
                invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary, 21, 5);
        }
        else if (string.Equals(mode, "Binary", StringComparison.OrdinalIgnoreCase))
        {
            Cv2.Threshold(gray, mask, context.Parameters.GetDouble("Threshold", 120), 255,
                invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary);
        }
        else
        {
            Cv2.Threshold(gray, mask, 0, 255, ThresholdTypes.Otsu | (invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary));
        }

        var openKernel = Math.Max(0, context.Parameters.GetInt("OpenKernel", 0));
        if (openKernel > 0)
        {
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(openKernel | 1, openKernel | 1));
            Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel);
        }

        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var minArea = context.Parameters.GetDouble("MinArea", 40);
        var maxArea = context.Parameters.GetDouble("MaxArea", 10_000_000);
        if (maxArea < minArea) (minArea, maxArea) = (maxArea, minArea);
        var minCircularity = context.Parameters.GetDouble("MinCircularity", 0);

        var blobs = new List<Blob>();
        foreach (var contour in contours.OrderByDescending(c => Cv2.ContourArea(c)))
        {
            var area = Cv2.ContourArea(contour);
            if (area < minArea || area > maxArea) continue;

            var perimeter = Cv2.ArcLength(contour, true);
            var circularity = perimeter <= 1e-6 ? 0 : Math.Clamp(4 * Math.PI * area / (perimeter * perimeter), 0, 1);
            if (circularity < minCircularity) continue;

            var rect = Cv2.BoundingRect(contour);
            var moments = Cv2.Moments(contour);
            var cx = moments.M00 <= 1e-6 ? rect.X + rect.Width / 2d : moments.M10 / moments.M00;
            var cy = moments.M00 <= 1e-6 ? rect.Y + rect.Height / 2d : moments.M01 / moments.M00;
            blobs.Add(new Blob(rect, new Point2f((float)cx, (float)cy), area, circularity));
        }

        var annotated = EnsureBgr(roi.Image);
        if (context.Parameters.GetBool("Draw", true))
        {
            foreach (var blob in blobs)
            {
                var rect = blob.Rect;
                Cv2.Rectangle(annotated, rect, new Scalar(80, 220, 120), 1, LineTypes.AntiAlias);
                Cv2.Circle(annotated, new Point((int)blob.Center.X, (int)blob.Center.Y), 3,
                    new Scalar(60, 180, 255), -1, LineTypes.AntiAlias);
            }
        }

        var minCount = context.Parameters.GetInt("MinCount", 0);
        var maxCount = context.Parameters.GetInt("MaxCount", 100000);
        if (maxCount < minCount) (minCount, maxCount) = (maxCount, minCount);
        var passed = blobs.Count >= minCount && blobs.Count <= maxCount ? 1d : 0d;

        var centers = JsonSerializer.Serialize(blobs.Select(b => new
        {
            x = b.Center.X + roi.Rect.X,
            y = b.Center.Y + roi.Rect.Y,
            width = b.Rect.Width,
            height = b.Rect.Height,
            area = b.Area,
            circularity = b.Circularity
        }));

        var totalArea = blobs.Sum(b => b.Area);
        var maxBlobArea = blobs.Count == 0 ? 0 : blobs.Max(b => b.Area);

        var payload = Wrap(annotated);
        var maskPayload = Wrap(mask.Clone());
        var blobData = new BlobData
        {
            Count = blobs.Count,
            TotalArea = totalArea,
            MaxArea = maxBlobArea,
            Passed = passed > 0,
            Items = blobs.Select(b => new BlobItemData
            {
                X = b.Center.X + roi.Rect.X,
                Y = b.Center.Y + roi.Rect.Y,
                Width = b.Rect.Width,
                Height = b.Rect.Height,
                Area = b.Area,
                Circularity = b.Circularity
            }).ToArray(),
            SourceNodeId = context.Node.Id,
            SourceNodeName = context.Node.Name
        };
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Count"] = blobs.Count,
            ["TotalArea"] = totalArea,
            ["MaxArea"] = maxBlobArea,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["Mask"] = maskPayload,
                ["BlobData"] = blobData,
                ["Count"] = (double)blobs.Count,
                ["TotalArea"] = totalArea,
                ["MaxArea"] = maxBlobArea,
                ["Centers"] = centers,
                ["Passed"] = passed
            },
            payload,
            metrics));
    }
}