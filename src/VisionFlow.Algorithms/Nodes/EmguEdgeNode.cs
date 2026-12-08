using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;
using CvMat = OpenCvSharp.Mat;
using EmguCvMat = Emgu.CV.Mat;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// Emgu.CV 边缘节点：演示双图像库协同。
/// OpenCvSharp Mat 与 Emgu Mat 之间通过 PNG 编码桥接，避免不同版本的原生句柄互操作问题。
/// </summary>
[AlgorithmNode("emgu.edge")]
public sealed class EmguEdgeNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "emgu.edge",
        DisplayName = "Emgu 边缘",
        Category = "检测",
        Description = "使用 Emgu.CV 执行 Canny 边缘检测，用于验证 Emgu 插件链路。",
        Icon = "VectorLine",
        AccentColor = "#26C6DA",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition> { new("Image", "边缘图", "Image") },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Number("LowThreshold", "低阈值", 50, 0, 500, 1),
            ParameterDefinition.Number("HighThreshold", "高阈值", 150, 0, 500, 1)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        var low = context.Parameters.GetDouble("LowThreshold", 50);
        var high = context.Parameters.GetDouble("HighThreshold", 150);

        context.Report(0.25);

        Cv2.ImEncode(".png", roi.Image, out var sourceBytes);
        using var emguSource = new EmguCvMat();
        Emgu.CV.CvInvoke.Imdecode(sourceBytes, Emgu.CV.CvEnum.ImreadModes.Color, emguSource);
        using var emguGray = new EmguCvMat();
        Emgu.CV.CvInvoke.CvtColor(emguSource, emguGray, Emgu.CV.CvEnum.ColorConversion.Bgr2Gray);

        context.Report(0.55);

        using var emguEdges = new EmguCvMat();
        Emgu.CV.CvInvoke.Canny(emguGray, emguEdges, low, high);

        var edgeBytes = Emgu.CV.CvInvoke.Imencode(".png", emguEdges);
        var resultMat = edgeBytes is null
            ? throw new InvalidOperationException("Emgu.CV 边缘图编码失败")
            : Cv2.ImDecode(edgeBytes, ImreadModes.Grayscale);

        var edgeCount = Cv2.CountNonZero(resultMat);
        var payload = Wrap(resultMat);
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["EdgePixels"] = edgeCount,
            ["Engine"] = 1
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?> { ["Image"] = payload },
            payload,
            metrics));
    }
}
