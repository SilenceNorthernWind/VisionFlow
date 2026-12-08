using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

[AlgorithmNode("image.blur")]
public sealed class BlurNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.blur",
        DisplayName = "高斯滤波",
        Category = "预处理",
        Description = "高斯平滑，抑制噪声。核大小自动修正为奇数。",
        Icon = "Blur",
        AccentColor = "#42A5F5",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition> { new("Image", "滤波图", "Image") },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Integer("Kernel", "核大小", 5, 1, 31, 2, "px"),
            ParameterDefinition.Number("Sigma", "Sigma", 0, 0, 20, 0.1)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        var kernel = context.Parameters.GetInt("Kernel", 5);
        if (kernel < 1) kernel = 1;
        if (kernel % 2 == 0) kernel++;

        var sigma = context.Parameters.GetDouble("Sigma", 0);
        context.Report(0.4);

        var output = new Mat();
        Cv2.GaussianBlur(roi.Image, output, new Size(kernel, kernel), sigma);
        var payload = Wrap(output);
        context.Report(1);

        var metrics = new Dictionary<string, double> { ["Kernel"] = kernel, ["Sigma"] = sigma };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?> { ["Image"] = payload },
            payload,
            metrics));
    }
}
