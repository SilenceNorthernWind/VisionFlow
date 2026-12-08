using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 图像增强：亮度对比度、伽马、CLAHE、锐化、降噪与反色，
/// 用于改善低对比度、偏暗或噪声较大的成像效果。
/// </summary>
[AlgorithmNode("image.enhance")]
public sealed class ImageEnhanceNode : AlgorithmNodeBase
{
    private static readonly string[] Modes = { "亮度对比度", "伽马", "CLAHE", "锐化", "降噪", "反色" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.enhance",
        DisplayName = "图像增强",
        Category = "图像处理",
        Description = "调整亮度对比度、伽马曲线，或使用 CLAHE、锐化、降噪增强图像细节。",
        Icon = "ImageEdit",
        AccentColor = "#FFB300",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "增强图", "Image"),
            new("Mean", "平均灰度", "Number"),
            new("StdDev", "灰度标准差", "Number"),
            new("Passed", "完成", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "增强方式", Modes, "亮度对比度"),
            ParameterDefinition.Number("Brightness", "亮度偏移", 0, -100, 100, 1),
            ParameterDefinition.Number("Contrast", "对比度", 1, 0.1, 3, 0.05),
            ParameterDefinition.Number("Gamma", "伽马", 1, 0.1, 5, 0.05),
            ParameterDefinition.Number("Amount", "锐化/降噪强度", 1, 0, 3, 0.05),
            ParameterDefinition.Number("ClipLimit", "CLAHE 对比度限制", 2, 0.1, 40, 0.1),
            ParameterDefinition.Integer("TileSize", "CLAHE 网格", 8, 1, 64, 1)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var bgr = EnsureBgr(roi.Image);
        using var output = new Mat();

        var mode = context.Parameters.GetString("Mode", "亮度对比度");
        var amount = Math.Clamp(context.Parameters.GetDouble("Amount", 1), 0, 3);

        switch (mode)
        {
            case "伽马":
            {
                var gamma = Math.Clamp(context.Parameters.GetDouble("Gamma", 1), 0.1, 5);
                using var lut = BuildGammaLut(gamma);
                Cv2.LUT(bgr, lut, output);
                break;
            }

            case "CLAHE":
            {
                using var lab = new Mat();
                Cv2.CvtColor(bgr, lab, ColorConversionCodes.BGR2Lab);
                var planes = Cv2.Split(lab);
                using (var clahe = Cv2.CreateCLAHE(
                           Math.Clamp(context.Parameters.GetDouble("ClipLimit", 2), 0.1, 40),
                           new Size(Math.Clamp(context.Parameters.GetInt("TileSize", 8), 1, 64),
                               Math.Clamp(context.Parameters.GetInt("TileSize", 8), 1, 64))))
                {
                    clahe.Apply(planes[0], planes[0]);
                }

                using var merged = new Mat();
                Cv2.Merge(planes, merged);
                Cv2.CvtColor(merged, output, ColorConversionCodes.Lab2BGR);
                foreach (var plane in planes)
                {
                    plane.Dispose();
                }

                break;
            }

            case "锐化":
            {
                using var blur = new Mat();
                Cv2.GaussianBlur(bgr, blur, new Size(0, 0), 1.5);
                Cv2.AddWeighted(bgr, 1 + amount, blur, -amount, 0, output);
                break;
            }

            case "降噪":
            {
                var sigma = 10 + amount * 40;
                Cv2.BilateralFilter(bgr, output, 9, sigma, sigma);
                break;
            }

            case "反色":
                Cv2.BitwiseNot(bgr, output);
                break;

            default:
            {
                var brightness = Math.Clamp(context.Parameters.GetDouble("Brightness", 0), -100, 100);
                var contrast = Math.Clamp(context.Parameters.GetDouble("Contrast", 1), 0.1, 3);
                Cv2.ConvertScaleAbs(bgr, output, contrast, brightness);
                break;
            }
        }

        using var gray = EnsureGray(output);
        Cv2.MeanStdDev(gray, out var mean, out var stdDev);

        var payload = Wrap(output.Clone());
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Mean"] = mean.Val0,
            ["StdDev"] = stdDev.Val0,
            ["Passed"] = 1
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Mean"] = mean.Val0,
                ["StdDev"] = stdDev.Val0,
                ["Passed"] = 1d
            },
            payload,
            metrics));
    }

    private static Mat BuildGammaLut(double gamma)
    {
        var lut = new Mat(1, 256, MatType.CV_8UC1);
        for (var i = 0; i < 256; i++)
        {
            var value = Math.Pow(i / 255d, gamma) * 255d;
            lut.Set(0, i, (byte)Math.Clamp((int)Math.Round(value), 0, 255));
        }

        return lut;
    }
}