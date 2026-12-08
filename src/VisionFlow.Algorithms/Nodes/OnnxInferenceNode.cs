using System.Globalization;
using System.Text;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 通用 ONNX 模型推理。模型文件为标准 .onnx，推理后端使用 Microsoft.ML.OnnxRuntime，
/// 适合分类、回归与自定义张量输出模型。
/// </summary>
[AlgorithmNode("ai.onnx")]
public sealed class OnnxInferenceNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "ai.onnx",
        DisplayName = "ONNX 模型推理",
        Category = "AI",
        Description = "导入 .onnx 模型并对输入图像做一次前向推理，输出张量统计、TopK 数值与结果文本。",
        Icon = "CubeOutline",
        AccentColor = "#7E57C2",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "输入图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Text", "结果文本", "Text"),
            new("Values", "TopK 数值", "Text"),
            new("TopKIndex", "TopK 索引", "Text"),
            new("Max", "最大值", "Number"),
            new("Min", "最小值", "Number"),
            new("Mean", "平均值", "Number"),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.OnnxModel("ModelPath", ".onnx 模型路径", "在属性面板中选择 .onnx 模型文件。"),
            ParameterDefinition.Integer("InputWidth", "输入宽度", 640, 16, 8192, 1, "px"),
            ParameterDefinition.Integer("InputHeight", "输入高度", 640, 16, 8192, 1, "px"),
            ParameterDefinition.Number("Scale", "像素缩放", 1d / 255d, 0.000001, 1000, 0.0001),
            ParameterDefinition.Text("Mean", "均值 (B,G,R)", "0,0,0"),
            ParameterDefinition.Boolean("SwapRB", "交换 R/B 通道", true),
            ParameterDefinition.Text("OutputName", "输出层名称", string.Empty, "留空使用模型默认输出层。"),
            ParameterDefinition.Integer("TopK", "TopK 数量", 10, 1, 1000, 1),
            ParameterDefinition.Boolean("DrawOverlay", "在图像上绘制摘要", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var modelPath = context.Parameters.GetString("ModelPath");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            return Task.FromResult(NodeResult.Failure(".onnx 模型不存在，请在属性面板中选择模型文件。", modelPath));
        }

        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        var width = Math.Clamp(context.Parameters.GetInt("InputWidth", 640), 16, 8192);
        var height = Math.Clamp(context.Parameters.GetInt("InputHeight", 640), 16, 8192);
        var scale = context.Parameters.GetDouble("Scale", 1d / 255d);
        var mean = DnnModelSupport.ParseMean(context.Parameters.GetString("Mean", "0,0,0"));
        var swapRb = context.Parameters.GetBool("SwapRB", true);
        var outputName = context.Parameters.GetString("OutputName");
        var topK = Math.Clamp(context.Parameters.GetInt("TopK", 10), 1, 1000);
        var drawOverlay = context.Parameters.GetBool("DrawOverlay", true);

        context.Report(0.15, "正在加载模型");

        using var bgr = DnnModelSupport.EnsureBgr(roi.Image);
        var model = OnnxSessionCache.Acquire(modelPath);
        (width, height) = model.ResolveInputSize(width, height);

        var input = OnnxInputBuilder.FromBgr(bgr, width, height, scale, mean, swapRb, letterbox: false,
            out _, out _, out _);

        context.Report(0.5, "正在推理");

        var outputs = model.Run(input, outputName);
        var output = OnnxModelHandle.First(outputs, outputName);

        context.Report(0.85, "正在解析结果");

        var total = output.Total;
        if (total <= 0)
        {
            return Task.FromResult(NodeResult.Failure("模型没有返回有效数值。"));
        }

        var values = output.Data;

        var min = values.Min();
        var max = values.Max();
        var meanValue = values.Average(v => (double)v);

        var top = values
            .Select((value, index) => (Value: value, Index: index))
            .OrderByDescending(x => Math.Abs(x.Value))
            .Take(topK)
            .ToList();

        var text = $"ONNX 输出 {total} 个数值：min={min:0.####} max={max:0.####} mean={meanValue:0.####}";
        var topText = string.Join(", ", top.Select(t => t.Value.ToString("0.#####", CultureInfo.InvariantCulture)));
        var indexText = string.Join(", ", top.Select(t => t.Index));

        var annotated = drawOverlay ? bgr.Clone() : bgr.Clone();
        if (drawOverlay)
        {
            Cv2.Rectangle(annotated, new Rect(10, 10, Math.Min(bgr.Width - 12, 360), 52), new Scalar(24, 24, 24), -1);
            Cv2.PutText(annotated, $"ONNX max={max:0.###} mean={meanValue:0.###}", new Point(18, 44),
                HersheyFonts.HersheyPlain, 0.75, new Scalar(235, 235, 235), 1, LineTypes.AntiAlias);
        }

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Max"] = max,
            ["Min"] = min,
            ["Mean"] = meanValue,
            ["Count"] = total
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Text"] = text,
                ["Values"] = topText,
                ["TopKIndex"] = indexText,
                ["Max"] = (double)max,
                ["Min"] = (double)min,
                ["Mean"] = meanValue,
                ["Success"] = "true"
            },
            payload,
            metrics));
    }
}
