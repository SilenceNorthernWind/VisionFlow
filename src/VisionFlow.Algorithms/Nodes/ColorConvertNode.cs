using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 颜色空间转换：在 BGR、灰度、HSV、Lab、XYZ、YCrCb 之间转换，
/// 为颜色分割、特征提取和颜色稳定性检查提供输入。
/// </summary>
[AlgorithmNode("image.colorconvert")]
public sealed class ColorConvertNode : AlgorithmNodeBase
{
    private static readonly string[] Modes = { "灰度", "HSV", "Lab", "XYZ", "YCrCb", "RGB" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.colorconvert",
        DisplayName = "颜色转换",
        Category = "图像处理",
        Description = "把输入图像转换到灰度、HSV、Lab、XYZ、YCrCb 或 RGB 颜色空间。",
        Icon = "Palette",
        AccentColor = "#FFB300",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "转换图", "Image"),
            new("Channels", "通道数", "Number"),
            new("Mean", "平均灰度", "Number"),
            new("Passed", "完成", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "目标空间", Modes, "灰度")
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var bgr = EnsureBgr(roi.Image);
        using var output = new Mat();

        var mode = context.Parameters.GetString("Mode", "灰度");
        switch (mode)
        {
            case "HSV":
                Cv2.CvtColor(bgr, output, ColorConversionCodes.BGR2HSV);
                break;
            case "Lab":
                Cv2.CvtColor(bgr, output, ColorConversionCodes.BGR2Lab);
                break;
            case "XYZ":
                Cv2.CvtColor(bgr, output, ColorConversionCodes.BGR2XYZ);
                break;
            case "YCrCb":
                Cv2.CvtColor(bgr, output, ColorConversionCodes.BGR2YCrCb);
                break;
            case "RGB":
                Cv2.CvtColor(bgr, output, ColorConversionCodes.BGR2RGB);
                break;
            default:
                Cv2.CvtColor(bgr, output, ColorConversionCodes.BGR2GRAY);
                break;
        }

        using var gray = EnsureGray(output);
        var mean = Cv2.Mean(gray).Val0;

        var payload = Wrap(output.Clone());
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Channels"] = output.Channels(),
            ["Mean"] = mean,
            ["Passed"] = 1
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Channels"] = (double)output.Channels(),
                ["Mean"] = mean,
                ["Passed"] = 1d
            },
            payload,
            metrics));
    }
}