using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

[AlgorithmNode("image.morphology")]
public sealed class MorphologyNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.morphology",
        DisplayName = "形态学",
        Category = "预处理",
        Description = "腐蚀、膨胀、开运算、闭运算，用于去噪或连通区域。",
        Icon = "VectorSquare",
        AccentColor = "#8D6E63",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition> { new("Image", "形态学图", "Image") },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Operation", "操作", new[] { "Erode", "Dilate", "Open", "Close" }, "Open"),
            ParameterDefinition.Integer("Kernel", "核大小", 3, 1, 31, 2, "px"),
            ParameterDefinition.Integer("Iterations", "迭代次数", 1, 1, 20, 1)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        var kernelSize = Math.Clamp(context.Parameters.GetInt("Kernel", 3), 1, 31);
        var iterations = Math.Clamp(context.Parameters.GetInt("Iterations", 1), 1, 20);
        var operation = context.Parameters.GetString("Operation", "Open");

        context.Report(0.3);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kernelSize, kernelSize));
        var output = new Mat();

        switch (operation.ToUpperInvariant())
        {
            case "ERODE":
                Cv2.Erode(roi.Image, output, kernel, iterations: iterations);
                break;
            case "DILATE":
                Cv2.Dilate(roi.Image, output, kernel, iterations: iterations);
                break;
            case "CLOSE":
                Cv2.MorphologyEx(roi.Image, output, MorphTypes.Close, kernel, iterations: iterations);
                break;
            default:
                Cv2.MorphologyEx(roi.Image, output, MorphTypes.Open, kernel, iterations: iterations);
                break;
        }

        var payload = Wrap(output);
        context.Report(1);

        var metrics = new Dictionary<string, double> { ["Kernel"] = kernelSize, ["Iterations"] = iterations };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?> { ["Image"] = payload },
            payload,
            metrics));
    }
}
