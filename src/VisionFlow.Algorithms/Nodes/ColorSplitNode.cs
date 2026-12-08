using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 颜色分割：按 HSV 或 BGR 阈值区间提取颜色区域，
/// 输出掩膜、面积占比与叠加图，可用于颜色分选和缺色检查。
/// </summary>
[AlgorithmNode("image.colorsplit")]
public sealed class ColorSplitNode : AlgorithmNodeBase
{
    private static readonly string[] Spaces = { "HSV", "BGR" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.colorsplit",
        DisplayName = "颜色分割",
        Category = "图像处理",
        Description = "按 HSV / BGR 阈值提取指定颜色，输出掩膜、面积占比与叠加图。",
        Icon = "InvertColors",
        AccentColor = "#FFB300",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "叠加图", "Image"),
            new("Mask", "颜色掩膜", "Image"),
            new("Ratio", "面积占比", "Number"),
            new("Area", "像素面积", "Number"),
            new("Passed", "是否达标", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("ColorSpace", "颜色空间", Spaces, "HSV"),
            ParameterDefinition.Integer("MinH", "H 下限", 0, 0, 255, 1, null, "HSV 时 H 取 0-179。"),
            ParameterDefinition.Integer("MaxH", "H 上限", 30, 0, 255, 1),
            ParameterDefinition.Integer("MinS", "S 下限", 40, 0, 255, 1),
            ParameterDefinition.Integer("MaxS", "S 上限", 255, 0, 255, 1),
            ParameterDefinition.Integer("MinV", "V 下限", 40, 0, 255, 1),
            ParameterDefinition.Integer("MaxV", "V 上限", 255, 0, 255, 1),
            ParameterDefinition.Integer("OpenKernel", "开运算核", 3, 1, 31, 2, "px"),
            ParameterDefinition.Number("MinRatio", "面积占比下限", 0, 0, 1, 0.01),
            ParameterDefinition.Boolean("Draw", "绘制叠加图", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var bgr = EnsureBgr(roi.Image);
        using var mask = new Mat();

        var space = context.Parameters.GetString("ColorSpace", "HSV");
        using var working = new Mat();
        var isBgr = string.Equals(space, "BGR", StringComparison.OrdinalIgnoreCase);

        if (isBgr)
        {
            bgr.CopyTo(working);
        }
        else
        {
            Cv2.CvtColor(bgr, working, ColorConversionCodes.BGR2HSV);
        }

        var minH = Math.Clamp(context.Parameters.GetInt("MinH", 0), 0, 255);
        var maxH = Math.Clamp(context.Parameters.GetInt("MaxH", 30), 0, 255);
        var minS = Math.Clamp(context.Parameters.GetInt("MinS", 40), 0, 255);
        var maxS = Math.Clamp(context.Parameters.GetInt("MaxS", 255), 0, 255);
        var minV = Math.Clamp(context.Parameters.GetInt("MinV", 40), 0, 255);
        var maxV = Math.Clamp(context.Parameters.GetInt("MaxV", 255), 0, 255);

        var lower = new Scalar(Math.Min(minH, maxH), Math.Min(minS, maxS), Math.Min(minV, maxV));
        var upper = new Scalar(Math.Max(minH, maxH), Math.Max(minS, maxS), Math.Max(minV, maxV));

        if (!isBgr && minH > maxH)
        {
            using var first = new Mat();
            using var second = new Mat();
            Cv2.InRange(working, new Scalar(minH, lower.Val1, lower.Val2), new Scalar(179, upper.Val1, upper.Val2), first);
            Cv2.InRange(working, new Scalar(0, lower.Val1, lower.Val2), new Scalar(maxH, upper.Val1, upper.Val2), second);
            Cv2.BitwiseOr(first, second, mask);
        }
        else
        {
            Cv2.InRange(working, lower, upper, mask);
        }

        var kernelSize = Math.Clamp(context.Parameters.GetInt("OpenKernel", 3), 1, 31);
        if (kernelSize % 2 == 0)
        {
            kernelSize++;
        }

        if (kernelSize > 1)
        {
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kernelSize, kernelSize));
            Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel);
        }

        var total = Math.Max(1, mask.Width * mask.Height);
        var area = Cv2.CountNonZero(mask);
        var ratio = area / (double)total;
        var minRatio = Math.Clamp(context.Parameters.GetDouble("MinRatio", 0), 0, 1);
        var passed = ratio >= minRatio ? 1d : 0d;

        using var annotated = bgr.Clone();
        if (context.Parameters.GetBool("Draw", true))
        {
            annotated.SetTo(new Scalar(60, 200, 255), mask);
            var label = $"COLOR {ratio:P2}";
            Cv2.PutText(annotated, label, new Point(12, 28), HersheyFonts.HersheyPlain, 0.9,
                passed > 0 ? new Scalar(80, 230, 120) : new Scalar(60, 60, 235), 2, LineTypes.AntiAlias);
        }

        var payload = Wrap(annotated.Clone());
        var maskPayload = Wrap(mask.Clone());
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Ratio"] = ratio,
            ["Area"] = area,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Mask"] = maskPayload,
                ["Ratio"] = ratio,
                ["Area"] = (double)area,
                ["Passed"] = passed
            },
            payload,
            metrics));
    }
}