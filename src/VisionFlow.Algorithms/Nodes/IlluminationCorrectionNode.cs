using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 光照校正：用背景估计或自适应直方图均衡削弱光照不均，
/// 为后续阈值、边缘与字符识别提供稳定的灰度图像。
/// </summary>
[AlgorithmNode("image.illumination")]
public sealed class IlluminationCorrectionNode : AlgorithmNodeBase
{
    private static readonly string[] Modes = { "高斯背景", "形态学背景", "CLAHE", "顶帽", "底帽" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.illumination",
        DisplayName = "光照校正",
        Category = "图像处理",
        Description = "估计背景光照并做归一化，或用 CLAHE / 顶帽 / 底帽突出局部细节。",
        Icon = "WhiteBalanceSunny",
        AccentColor = "#FFB300",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "校正图", "Image"),
            new("MeanBefore", "校正前均值", "Number"),
            new("MeanAfter", "校正后均值", "Number"),
            new("Passed", "完成", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "校正方式", Modes, "高斯背景"),
            ParameterDefinition.Integer("Kernel", "背景核大小", 31, 3, 501, 2, "px",
                "奇数核；越大越只保留大范围光照变化。"),
            ParameterDefinition.Number("Strength", "校正强度", 1, 0, 2, 0.05),
            ParameterDefinition.Number("ClipLimit", "CLAHE 对比度限制", 2, 0.1, 40, 0.1),
            ParameterDefinition.Integer("TileSize", "CLAHE 网格", 8, 1, 64, 1)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var gray = EnsureGray(roi.Image);
        var meanBefore = Cv2.Mean(gray).Val0;

        var mode = context.Parameters.GetString("Mode", "高斯背景");
        var strength = Math.Clamp(context.Parameters.GetDouble("Strength", 1), 0, 2);
        var kernelSize = OddKernel(context.Parameters.GetInt("Kernel", 31));
        using var output = new Mat();

        switch (mode)
        {
            case "CLAHE":
                using (var clahe = Cv2.CreateCLAHE(
                           Math.Clamp(context.Parameters.GetDouble("ClipLimit", 2), 0.1, 40),
                           new Size(Math.Clamp(context.Parameters.GetInt("TileSize", 8), 1, 64),
                               Math.Clamp(context.Parameters.GetInt("TileSize", 8), 1, 64))))
                {
                    clahe.Apply(gray, output);
                }

                break;

            case "形态学背景":
                using (var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kernelSize, kernelSize)))
                using (var background = new Mat())
                {
                    Cv2.MorphologyEx(gray, background, MorphTypes.Close, kernel);
                    NormalizeByBackground(gray, background, output, strength);
                }

                break;

            case "顶帽":
                using (var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kernelSize, kernelSize)))
                {
                    Cv2.MorphologyEx(gray, output, MorphTypes.TopHat, kernel);
                }

                break;

            case "底帽":
                using (var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kernelSize, kernelSize)))
                {
                    Cv2.MorphologyEx(gray, output, MorphTypes.BlackHat, kernel);
                }

                break;

            default:
                using (var background = new Mat())
                {
                    Cv2.GaussianBlur(gray, background, new Size(kernelSize, kernelSize), 0);
                    NormalizeByBackground(gray, background, output, strength);
                }

                break;
        }

        var meanAfter = Cv2.Mean(output).Val0;
        var payload = Wrap(output.Clone());
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["MeanBefore"] = meanBefore,
            ["MeanAfter"] = meanAfter,
            ["Passed"] = 1
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["MeanBefore"] = meanBefore,
                ["MeanAfter"] = meanAfter,
                ["Passed"] = 1d
            },
            payload,
            metrics));
    }

    private static void NormalizeByBackground(Mat gray, Mat background, Mat output, double strength)
    {
        using var source32 = new Mat();
        using var background32 = new Mat();
        gray.ConvertTo(source32, MatType.CV_32F);
        background.ConvertTo(background32, MatType.CV_32F);
        using (var lowMask = new Mat())
        {
            Cv2.Compare(background32, new Scalar(1), lowMask, CmpType.LT);
            background32.SetTo(new Scalar(1), lowMask);
        }

        using var normalized = new Mat();
        Cv2.Divide(source32, background32, normalized, 255);
        using var flat = new Mat();
        normalized.ConvertTo(flat, MatType.CV_8UC1);

        if (strength >= 0.999)
        {
            flat.CopyTo(output);
        }
        else
        {
            Cv2.AddWeighted(gray, 1 - strength, flat, strength, 0, output);
        }
    }

    private static int OddKernel(int value)
    {
        var size = Math.Clamp(value, 3, 501);
        return size % 2 == 0 ? size + 1 : size;
    }
}