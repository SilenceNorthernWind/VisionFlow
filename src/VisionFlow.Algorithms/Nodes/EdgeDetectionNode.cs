using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

[AlgorithmNode("image.edge")]
public sealed class EdgeDetectionNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.edge",
        DisplayName = "边缘检测",
        Category = "检测",
        Description = "Canny 边缘检测，双阈值控制边缘强度。",
        Icon = "ChartTimelineVariant",
        AccentColor = "#FFA726",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition> { new("Image", "边缘图", "Image") },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Number("LowThreshold", "低阈值", 60, 0, 500, 1),
            ParameterDefinition.Number("HighThreshold", "高阈值", 160, 0, 500, 1),
            ParameterDefinition.Integer("Aperture", "孔径", 3, 3, 7, 2)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var gray = EnsureGray(roi.Image);
        var low = context.Parameters.GetDouble("LowThreshold", 60);
        var high = context.Parameters.GetDouble("HighThreshold", 160);
        if (high < low) (low, high) = (high, low);

        var aperture = Math.Clamp(context.Parameters.GetInt("Aperture", 3), 3, 7);
        if (aperture % 2 == 0) aperture++;

        context.Report(0.4);
        var output = new Mat();
        Cv2.Canny(gray, output, low, high, aperture, true);

        var edgeCount = Cv2.CountNonZero(output);
        var payload = Wrap(output);
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["EdgePixels"] = edgeCount,
            ["EdgeRatio"] = edgeCount / (double)Math.Max(1, output.Width * output.Height)
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?> { ["Image"] = payload },
            payload,
            metrics));
    }
}
