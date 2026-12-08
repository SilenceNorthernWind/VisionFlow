using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

[AlgorithmNode("image.threshold")]
public sealed class ThresholdNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.threshold",
        DisplayName = "二值化",
        Category = "预处理",
        Description = "全局阈值或 Otsu 自动阈值分割，可反转前景背景。",
        Icon = "ContrastBox",
        AccentColor = "#7E57C2",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition> { new("Image", "二值图", "Image") },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "阈值模式", new[] { "Binary", "Otsu", "Adaptive" }, "Binary"),
            ParameterDefinition.Number("Threshold", "阈值", 120, 0, 255, 1),
            ParameterDefinition.Number("MaxValue", "最大值", 255, 0, 255, 1),
            ParameterDefinition.Boolean("Invert", "反转", false),
            ParameterDefinition.Integer("BlockSize", "自适应块大小", 21, 3, 255, 2, "px", "仅 Adaptive 模式使用"),
            ParameterDefinition.Number("C", "自适应 C", 5, -50, 50, 1, null, "仅 Adaptive 模式使用")
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var gray = EnsureGray(roi.Image);
        var mode = context.Parameters.GetString("Mode", "Binary");
        var maxValue = context.Parameters.GetDouble("MaxValue", 255);
        var invert = context.Parameters.GetBool("Invert");
        var threshold = context.Parameters.GetDouble("Threshold", 120);

        context.Report(0.4);
        var output = new Mat();

        if (string.Equals(mode, "Otsu", StringComparison.OrdinalIgnoreCase))
        {
            var type = ThresholdTypes.Otsu | (invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary);
            threshold = Cv2.Threshold(gray, output, 0, maxValue, type);
        }
        else if (string.Equals(mode, "Adaptive", StringComparison.OrdinalIgnoreCase))
        {
            var blockSize = context.Parameters.GetInt("BlockSize", 21);
            if (blockSize < 3) blockSize = 3;
            if (blockSize % 2 == 0) blockSize++;
            var c = context.Parameters.GetDouble("C", 5);
            var type = invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
            Cv2.AdaptiveThreshold(gray, output, maxValue, AdaptiveThresholdTypes.GaussianC, type, blockSize, c);
        }
        else
        {
            var type = invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
            threshold = Cv2.Threshold(gray, output, threshold, maxValue, type);
        }

        var payload = Wrap(output);
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Threshold"] = threshold,
            ["ForegroundRatio"] = Cv2.CountNonZero(output) / (double)Math.Max(1, output.Width * output.Height)
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?> { ["Image"] = payload },
            payload,
            metrics));
    }
}
