using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

[AlgorithmNode("image.gray")]
public sealed class GrayScaleNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.gray",
        DisplayName = "灰度化",
        Category = "预处理",
        Description = "将彩色图像转换为单通道灰度图。",
        Icon = "FormatColorFill",
        AccentColor = "#5C6BC0",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition> { new("Image", "灰度图", "Image") },
        Parameters = RoiSupport.CreateParameterDefinitions()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        context.Report(0.3);

        using var gray = EnsureGray(roi.Image);
        var payload = Wrap(gray.Clone());
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Mean"] = Cv2.Mean(gray).Val0,
            ["Channels"] = gray.Channels()
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?> { ["Image"] = payload },
            payload,
            metrics));
    }
}
