using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>基于多边形逼近与圆度的形状分类：矩形、三角形、圆形、其他多边形。</summary>
[AlgorithmNode("vision.shape")]
public sealed class ShapeRecognitionNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.shape",
        DisplayName = "形状识别",
        Category = "识别",
        Description = "对轮廓做多边形逼近，按顶点数与圆度分类为矩形/三角形/圆形/多边形。",
        Icon = "ShapeOutline",
        AccentColor = "#AB47BC",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "二值图/边缘图", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Count", "目标数", "Number"),
            new("Rects", "矩形数", "Number"),
            new("Circles", "圆形数", "Number"),
            new("Triangles", "三角形数", "Number"),
            new("Summary", "识别摘要", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Number("MinArea", "最小面积", 400, 0, 10_000_000, 10, "px²"),
            ParameterDefinition.Number("Epsilon", "逼近系数", 0.03, 0.001, 0.2, 0.005),
            ParameterDefinition.Boolean("Draw", "绘制标注", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var gray = EnsureGray(roi.Image);
        var minArea = context.Parameters.GetDouble("MinArea", 400);
        var epsilonFactor = Math.Clamp(context.Parameters.GetDouble("Epsilon", 0.03), 0.001, 0.2);
        var draw = context.Parameters.GetBool("Draw", true);

        context.Report(0.2);
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        context.Report(0.55);

        var annotated = EnsureBgr(roi.Image);
        var rects = 0;
        var circles = 0;
        var triangles = 0;
        var others = 0;
        var counted = 0;

        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            if (area < minArea) continue;

            counted++;
            var perimeter = Cv2.ArcLength(contour, true);
            var circularity = perimeter <= 1 ? 0 : 4 * Math.PI * area / (perimeter * perimeter);
            var approx = Cv2.ApproxPolyDP(contour, epsilonFactor * perimeter, true);

            string label;
            Scalar color;

            if (circularity > 0.82)
            {
                circles++;
                label = $"CIRCLE {circularity:0.00}";
                color = new Scalar(120, 200, 255);
            }
            else if (approx.Length == 3)
            {
                triangles++;
                label = "TRIANGLE";
                color = new Scalar(255, 170, 90);
            }
            else if (approx.Length == 4)
            {
                rects++;
                label = "RECT";
                color = new Scalar(80, 230, 120);
            }
            else
            {
                others++;
                label = $"POLY-{approx.Length}";
                color = new Scalar(200, 180, 255);
            }

            if (draw)
            {
                Cv2.DrawContours(annotated, new[] { contour }, -1, color, 2, LineTypes.AntiAlias);
                var rect = Cv2.BoundingRect(contour);
                Cv2.PutText(annotated, label, new Point(rect.X, Math.Max(14, rect.Y - 6)),
                    HersheyFonts.HersheyPlain, 0.8, color, 1, LineTypes.AntiAlias);
            }
        }

        var summary = $"矩形 {rects} / 圆形 {circles} / 三角形 {triangles} / 其他 {others}";
        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Targets"] = counted,
            ["Rects"] = rects,
            ["Circles"] = circles,
            ["Triangles"] = triangles,
            ["Other"] = others
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["Count"] = counted,
                ["Rects"] = rects,
                ["Circles"] = circles,
                ["Triangles"] = triangles,
                ["Summary"] = summary
            },
            payload,
            metrics));
    }
}
