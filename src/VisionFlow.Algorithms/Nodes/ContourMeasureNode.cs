using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>轮廓测量：面积过滤、最小外接矩形，输出宽高/角度/面积并叠加标注。</summary>
[AlgorithmNode("vision.contours")]
public sealed class ContourMeasureNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.contours",
        DisplayName = "轮廓测量",
        Category = "测量",
        Description = "提取连通轮廓，按面积过滤，输出最大轮廓的宽、高、角度与面积。",
        Icon = "VectorPolyline",
        AccentColor = "#66BB6A",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "二值图", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Count", "轮廓数", "Number"),
            new("MaxArea", "最大面积", "Number"),
            new("Width", "宽度", "Number"),
            new("Height", "高度", "Number"),
            new("Angle", "角度", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Number("MinArea", "最小面积", 400, 0, 10_000_000, 10, "px²"),
            ParameterDefinition.Boolean("Draw", "绘制标注", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var gray = EnsureGray(roi.Image);
        var minArea = context.Parameters.GetDouble("MinArea", 400);
        var draw = context.Parameters.GetBool("Draw", true);

        context.Report(0.25);
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);

        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        context.Report(0.6);

        var selected = contours.Where(c => Cv2.ContourArea(c) >= minArea).ToList();
        var annotated = EnsureBgr(roi.Image);

        var maxArea = 0d;
        var maxWidth = 0d;
        var maxHeight = 0d;
        var maxAngle = 0d;

        foreach (var contour in selected)
        {
            var area = Cv2.ContourArea(contour);
            var rect = Cv2.MinAreaRect(contour);
            var box = Cv2.BoxPoints(rect);

            if (area > maxArea)
            {
                maxArea = area;
                maxWidth = rect.Size.Width;
                maxHeight = rect.Size.Height;
                maxAngle = rect.Angle;
            }

            if (draw)
            {
                var points = box.Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
                Cv2.Polylines(annotated, new[] { points }, true, new Scalar(80, 230, 120), 2, LineTypes.AntiAlias);
                var center = rect.Center;
                Cv2.Circle(annotated, new Point((int)center.X, (int)center.Y), 3, new Scalar(0, 255, 255), -1, LineTypes.AntiAlias);
                Cv2.PutText(annotated,
                    $"W={rect.Size.Width:0.0} H={rect.Size.Height:0.0} A={area:0}",
                    new Point((int)(center.X + 6), (int)(center.Y - 8)),
                    HersheyFonts.HersheyPlain, 0.75, new Scalar(160, 255, 200), 1, LineTypes.AntiAlias);
            }
        }

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Contours"] = selected.Count,
            ["MaxArea"] = maxArea,
            ["Width"] = maxWidth,
            ["Height"] = maxHeight,
            ["Angle"] = maxAngle
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["Count"] = selected.Count,
                ["MaxArea"] = maxArea,
                ["Width"] = maxWidth,
                ["Height"] = maxHeight,
                ["Angle"] = maxAngle
            },
            payload,
            metrics));
    }
}
