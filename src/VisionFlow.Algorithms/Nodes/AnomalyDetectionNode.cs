using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 良品学习缺陷检测：注册一张良品基准图，运行时对齐后做像素差异与形态学过滤，
/// 按缺陷数量/面积判定异常，适合划伤、脏污、缺料等外观检查。
/// </summary>
[AlgorithmNode("vision.anomaly")]
public sealed class AnomalyDetectionNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.anomaly",
        DisplayName = "良品学习缺陷",
        Category = "边缘学习",
        Description = "以良品样本为基准，对齐后比较差异区域，输出异常得分、缺陷数量与面积。",
        Icon = "ImageSearchOutline",
        AccentColor = "#E53935",
        SupportsRoi = true,
        SupportsTemplate = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "待检图像", "Image"),
            new("Reference", "良品基准", "Image", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Score", "异常得分", "Number"),
            new("DefectCount", "缺陷数量", "Number"),
            new("TotalArea", "缺陷总面积", "Number"),
            new("MaxArea", "最大缺陷面积", "Number"),
            new("Passed", "是否合格", "Number"),
            new("Details", "缺陷明细", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.File("TemplatePath", "良品基准图", "点击“学习模板”把当前 ROI 注册为良品样本。"),
            ParameterDefinition.Choice("MatchMode", "模板模式", new[] { "单模板", "多模板" }, "单模板"),
            ParameterDefinition.Multiline("TemplateGroup", "多模板列表", string.Empty,
                "每行一张良品模板；多模板时使用首个可用模板作为基准。"),
            ParameterDefinition.Boolean("Align", "基准对齐", true,
                "用良品样本在待检图中搜索最佳位置，抵消来料偏移。"),
            ParameterDefinition.Number("Threshold", "差异阈值", 25, 0, 255, 1),
            ParameterDefinition.Integer("BlurKernel", "平滑核", 3, 1, 31, 2, "px", "奇数核，用于抑制噪声。"),
            ParameterDefinition.Number("MinArea", "最小缺陷面积", 20, 0, 1_000_000, 5, "px²"),
            ParameterDefinition.Integer("MaxDefectCount", "允许缺陷数量", 0, 0, 100000, 1),
            ParameterDefinition.Number("MaxDefectArea", "允许最大缺陷面积", 0, 0, 10_000_000, 10, "px²"),
            ParameterDefinition.Boolean("Draw", "绘制缺陷", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);

        using var reference = LoadReference(context, roi.Image);
        if (reference is null || reference.Empty())
        {
            return Task.FromResult(Fail("没有良品基准，请点击“学习模板”注册良品样本或连接 Reference 输入。"));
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
            using var search = new Mat();
            Cv2.MatchTemplate(sourceGray, referenceGray, search, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(search, out _, out _, out _, out var location);
            offsetX = location.X;
            offsetY = location.Y;
            alignedSource = new Mat(sourceGray,
                new Rect(location.X, location.Y, referenceGray.Width, referenceGray.Height)).Clone();
            alignedReference = referenceGray.Clone();
        }
        else
        {
            alignedSource = sourceGray.Clone();
            if (referenceGray.Size() != sourceGray.Size())
            {
                alignedReference = new Mat();
                Cv2.Resize(referenceGray, alignedReference, sourceGray.Size(), 0, 0, InterpolationFlags.Area);
            }
            else
            {
                alignedReference = referenceGray.Clone();
            }
        }

        context.Report(0.4);

        using var sourceBlur = new Mat();
        using var referenceBlur = new Mat();
        var kernelSize = Math.Clamp(context.Parameters.GetInt("BlurKernel", 3), 1, 31);
        if (kernelSize % 2 == 0)
        {
            kernelSize++;
        }

        if (kernelSize > 1)
        {
            Cv2.GaussianBlur(alignedSource, sourceBlur, new Size(kernelSize, kernelSize), 0);
            Cv2.GaussianBlur(alignedReference, referenceBlur, new Size(kernelSize, kernelSize), 0);
        }
        else
        {
            alignedSource.CopyTo(sourceBlur);
            alignedReference.CopyTo(referenceBlur);
        }

        using var diff = new Mat();
        Cv2.Absdiff(sourceBlur, referenceBlur, diff);

        var threshold = Math.Clamp(context.Parameters.GetDouble("Threshold", 25), 0, 255);
        using var mask = new Mat();
        Cv2.Threshold(diff, mask, threshold, 255, ThresholdTypes.Binary);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel, iterations: 1);

        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var minArea = context.Parameters.GetDouble("MinArea", 20);
        var defects = new List<(Rect Rect, double Area)>();
        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            if (area >= minArea)
            {
                defects.Add((Cv2.BoundingRect(contour), area));
            }
        }

        var totalArea = defects.Sum(item => item.Area);
        var maxArea = defects.Count == 0 ? 0 : defects.Max(item => item.Area);
        var defectRatio = totalArea / Math.Max(1d, alignedSource.Width * (double)alignedSource.Height);
        var anomalyScore = Cv2.Mean(diff).Val0 / 255d;

        var maxCount = context.Parameters.GetInt("MaxDefectCount", 0);
        var maxDefectArea = context.Parameters.GetDouble("MaxDefectArea", 0);
        var passed = defects.Count <= maxCount && maxArea <= maxDefectArea ? 1d : 0d;

        var annotated = EnsureBgr(alignedSource);
        if (context.Parameters.GetBool("Draw", true))
        {
            foreach (var defect in defects)
            {
                Cv2.Rectangle(annotated, defect.Rect, new Scalar(50, 50, 255), 2, LineTypes.AntiAlias);
            }

            var label = $"{(passed > 0 ? "PASS" : "NG")} defects={defects.Count} area={totalArea:0}";
            Cv2.Rectangle(annotated, new Rect(8, 8, Math.Min(360, annotated.Width - 16), 34), new Scalar(28, 28, 28), -1);
            Cv2.PutText(annotated, label, new Point(16, 32), HersheyFonts.HersheyPlain, 0.85,
                passed > 0 ? new Scalar(80, 230, 120) : new Scalar(60, 60, 235), 1, LineTypes.AntiAlias);
        }

        var details = JsonSerializer.Serialize(new
        {
            offsetX,
            offsetY,
            anomalyScore,
            defectRatio,
            defects = defects.Select(item => new
            {
                x = item.Rect.X,
                y = item.Rect.Y,
                width = item.Rect.Width,
                height = item.Rect.Height,
                area = item.Area
            })
        });

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Score"] = anomalyScore,
            ["DefectCount"] = defects.Count,
            ["TotalArea"] = totalArea,
            ["MaxArea"] = maxArea,
            ["DefectRatio"] = defectRatio,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Score"] = anomalyScore,
                ["DefectCount"] = (double)defects.Count,
                ["TotalArea"] = totalArea,
                ["MaxArea"] = maxArea,
                ["Passed"] = passed,
                ["Details"] = details
            },
            payload,
            metrics));
    }

    private static Mat? LoadReference(NodeExecutionContext context, Mat sourceImage)
    {
        var input = GetImage(context, "Reference");
        if (input is not null)
        {
            return input.Clone();
        }

        var primaryPath = context.Parameters.GetString("TemplatePath").Trim();
        var paths = new List<string>();
        if (context.Parameters.GetString("MatchMode", "单模板").Contains("多", StringComparison.Ordinal))
        {
            paths.AddRange(context.Parameters.GetString("TemplateGroup")
                .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(path => path.Trim())
                .Where(path => path.Length > 0));
        }
        if (primaryPath.Length > 0 && !paths.Contains(primaryPath, StringComparer.OrdinalIgnoreCase))
        {
            paths.Insert(0, primaryPath);
        }

        using var sourceGray = EnsureGray(sourceImage);
        Mat? selected = null;
        var bestScore = double.NegativeInfinity;
        foreach (var path in paths.Where(File.Exists))
        {
            var candidate = Cv2.ImRead(path, ImreadModes.Color);
            if (candidate.Empty())
            {
                candidate.Dispose();
                continue;
            }

            var score = double.NegativeInfinity;
            using (var candidateGray = EnsureGray(candidate))
            {
                if (candidateGray.Width <= sourceGray.Width && candidateGray.Height <= sourceGray.Height)
                {
                    using var match = new Mat();
                    Cv2.MatchTemplate(sourceGray, candidateGray, match, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(match, out _, out var maxScore, out _, out _);
                    score = maxScore;
                }
            }

            if (selected is null || score > bestScore)
            {
                selected?.Dispose();
                selected = candidate;
                bestScore = score;
            }
            else
            {
                candidate.Dispose();
            }
        }

        return selected;
    }
}