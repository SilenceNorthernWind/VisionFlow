using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 轮廓比对 / 缺陷检测：把输入图像与基准图对齐后做灰度或边缘差异，
/// 统计缺陷区域数量与面积，并输出标注图与判定结果。
/// </summary>
[AlgorithmNode("vision.defect")]
public sealed class DefectInspectionNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.defect",
        DisplayName = "缺陷检测",
        Category = "检测",
        Description = "与基准图对齐后比较灰度或边缘差异，输出缺陷数量、面积与合格判定。",
        Icon = "AlertOctagonOutline",
        AccentColor = "#E53935",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "待检图像", "Image"),
            new("Reference", "基准图", "Image", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("DefectCount", "缺陷数", "Number"),
            new("TotalArea", "缺陷总面积", "Number"),
            new("MaxArea", "最大缺陷面积", "Number"),
            new("Passed", "是否合格", "Number"),
            new("Details", "缺陷明细", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.File("ReferencePath", "基准图路径",
                "也可以通过 Reference 输入端口连接上游图像。"),
            ParameterDefinition.Choice("Mode", "比对方式", new[] { "灰度差异", "边缘差异" }, "灰度差异"),
            ParameterDefinition.Number("Threshold", "差异阈值", 25, 0, 255, 1),
            ParameterDefinition.Number("MinArea", "最小缺陷面积", 20, 0, 1_000_000, 5, "px²"),
            ParameterDefinition.Number("MaxTotalArea", "允许缺陷总面积", 0, 0, 10_000_000, 10, "px²"),
            ParameterDefinition.Boolean("Align", "模板对齐", true,
                "勾选后用基准图在待检图中搜索最佳位置，抵消来料偏移。"),
            ParameterDefinition.Boolean("Draw", "绘制缺陷", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);

        using var reference = LoadReference(context);
        if (reference is null || reference.Empty())
        {
            return Task.FromResult(Fail("没有可用的基准图，请配置基准图路径或连接 Reference 输入"));
        }

        using var sourceGray = EnsureGray(roi.Image);
        using var referenceGray = EnsureGray(reference);
        var align = context.Parameters.GetBool("Align", true);
        var offsetX = 0;
        var offsetY = 0;

        Mat alignedSource;
        Mat alignedReference;

        if (align && referenceGray.Width <= sourceGray.Width && referenceGray.Height <= sourceGray.Height)
        {
            using var result = new Mat();
            Cv2.MatchTemplate(sourceGray, referenceGray, result, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(result, out _, out _, out _, out var location);
            offsetX = location.X;
            offsetY = location.Y;
            alignedSource = new Mat(sourceGray, new Rect(location.X, location.Y, referenceGray.Width, referenceGray.Height)).Clone();
            alignedReference = referenceGray.Clone();
        }
        else
        {
            if (referenceGray.Size() != sourceGray.Size())
            {
                var resized = new Mat();
                Cv2.Resize(referenceGray, resized, sourceGray.Size(), 0, 0, InterpolationFlags.Area);
                alignedReference = resized;
            }
            else
            {
                alignedReference = referenceGray.Clone();
            }

            alignedSource = sourceGray.Clone();
        }

        context.Report(0.45);

        var edgeMode = string.Equals(context.Parameters.GetString("Mode", "灰度差异"), "边缘差异", StringComparison.OrdinalIgnoreCase);
        using var diff = new Mat();

        if (edgeMode)
        {
            using var sourceEdges = new Mat();
            using var referenceEdges = new Mat();
            Cv2.Canny(alignedSource, sourceEdges, 50, 150);
            Cv2.Canny(alignedReference, referenceEdges, 50, 150);
            Cv2.Absdiff(sourceEdges, referenceEdges, diff);
        }
        else
        {
            Cv2.Absdiff(alignedSource, alignedReference, diff);
        }

        var threshold = Math.Clamp(context.Parameters.GetDouble("Threshold", 25), 0, 255);
        using var mask = new Mat();
        Cv2.Threshold(diff, mask, threshold, 255, ThresholdTypes.Binary);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel, iterations: 1);

        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var minArea = context.Parameters.GetDouble("MinArea", 20);
        var defects = new List<Rect>();
        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            if (area >= minArea)
            {
                defects.Add(Cv2.BoundingRect(contour));
            }
        }

        var annotated = EnsureBgr(alignedSource);
        if (context.Parameters.GetBool("Draw", true))
        {
            foreach (var defect in defects)
            {
                Cv2.Rectangle(annotated, defect, new Scalar(50, 50, 255), 2, LineTypes.AntiAlias);
            }
        }

        var totalArea = defects.Sum(d => (double)d.Width * d.Height);
        var maxArea = defects.Count == 0 ? 0 : defects.Max(d => (double)d.Width * d.Height);
        var maxTotalArea = context.Parameters.GetDouble("MaxTotalArea", 0);
        var passed = defects.Count == 0 || totalArea <= maxTotalArea ? 1d : 0d;

        var payload = Wrap(annotated);
        context.Report(1);

        var details = JsonSerializer.Serialize(new
        {
            mode = edgeMode ? "edge" : "gray",
            offsetX,
            offsetY,
            defects = defects.Select(d => new { x = d.X, y = d.Y, width = d.Width, height = d.Height }).ToArray(),
            totalArea,
            maxArea
        });

        var metrics = new Dictionary<string, double>
        {
            ["DefectCount"] = defects.Count,
            ["TotalArea"] = totalArea,
            ["MaxArea"] = maxArea,
            ["Passed"] = passed,
            ["OffsetX"] = offsetX,
            ["OffsetY"] = offsetY
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["DefectCount"] = defects.Count,
                ["TotalArea"] = totalArea,
                ["MaxArea"] = maxArea,
                ["Passed"] = passed,
                ["Details"] = details
            },
            payload,
            metrics));
    }

    private static Mat? LoadReference(NodeExecutionContext context)
    {
        var input = GetImage(context, "Reference");
        if (input is not null)
        {
            return input.Clone();
        }

        var path = context.Parameters.GetString("ReferencePath").Trim();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var image = Cv2.ImRead(path, ImreadModes.Color);
        return image.Empty() ? null : image;
    }
}