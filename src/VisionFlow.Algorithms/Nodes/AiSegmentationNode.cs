using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 语义分割：加载分割 .onnx，输出逐像素类别掩膜并叠加到原图上，
/// 同时给出前景占比与主类别，便于缺陷面积、区域占比等后续判定。
/// </summary>
[AlgorithmNode("ai.segment")]
public sealed class AiSegmentationNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "ai.segment",
        DisplayName = "语义分割",
        Category = "AI",
        Description = "对 ROI 图像执行 ONNX 语义分割，输出类别掩膜、前景占比和主类别叠加图。",
        Icon = "ShapePolygonPlus",
        AccentColor = "#7E57C2",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "输入图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "分割叠加图", "Image"),
            new("Mask", "类别掩膜", "Image"),
            new("ClassCount", "类别数量", "Number"),
            new("DominantClass", "主类别索引", "Number"),
            new("ForegroundRatio", "前景占比", "Number"),
            new("Details", "类别占比", "Text"),
            new("Passed", "是否达标", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.OnnxModel("ModelPath", ".onnx 模型路径", "分割模型，输出 (1,C,H,W) 或 (C,H,W) 得分图。"),
            ParameterDefinition.Integer("InputWidth", "输入宽度", 512, 16, 8192, 1, "px"),
            ParameterDefinition.Integer("InputHeight", "输入高度", 512, 16, 8192, 1, "px"),
            ParameterDefinition.Number("Scale", "像素缩放", 1d / 255d, 0.000001, 1000, 0.0001),
            ParameterDefinition.Text("Mean", "均值 (B,G,R)", "0,0,0"),
            ParameterDefinition.Boolean("SwapRB", "交换 R/B 通道", true),
            ParameterDefinition.Text("OutputName", "输出层名称", string.Empty, "留空使用模型默认输出层。"),
            ParameterDefinition.Integer("ClassIndex", "叠加类别", -1, -1, 255, 1, null, "-1 表示叠加所有前景类别。"),
            ParameterDefinition.Number("Alpha", "叠加透明度", 0.45, 0.05, 1, 0.05),
            ParameterDefinition.Number("MinRatio", "前景占比下限", 0, 0, 1, 0.01),
            ParameterDefinition.Boolean("Draw", "绘制叠加图", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var modelPath = context.Parameters.GetString("ModelPath");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            return Task.FromResult(NodeResult.Failure(".onnx 模型不存在，请在属性面板中选择分割模型。", modelPath));
        }

        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var bgr = DnnModelSupport.EnsureBgr(roi.Image);

        var width = Math.Clamp(context.Parameters.GetInt("InputWidth", 512), 16, 8192);
        var height = Math.Clamp(context.Parameters.GetInt("InputHeight", 512), 16, 8192);
        var scale = context.Parameters.GetDouble("Scale", 1d / 255d);
        var mean = DnnModelSupport.ParseMean(context.Parameters.GetString("Mean", "0,0,0"));
        var swapRb = context.Parameters.GetBool("SwapRB", true);
        var outputName = context.Parameters.GetString("OutputName");
        var classIndex = context.Parameters.GetInt("ClassIndex", -1);
        var alpha = Math.Clamp(context.Parameters.GetDouble("Alpha", 0.45), 0.05, 1);
        var minRatio = Math.Clamp(context.Parameters.GetDouble("MinRatio", 0), 0, 1);
        var draw = context.Parameters.GetBool("Draw", true);

        context.Report(0.15, "正在加载模型");

        var model = OnnxSessionCache.Acquire(modelPath);
        (width, height) = model.ResolveInputSize(width, height);

        var input = OnnxInferenceSupport.CreateInput(bgr, width, height, scale, mean, swapRb, letterbox: false,
            out _, out _, out _);

        context.Report(0.5, "正在推理");

        var outputs = model.Run(input, outputName);
        var output = OnnxModelHandle.First(outputs, outputName);

        context.Report(0.8, "正在解析掩膜");

        using var mask = OnnxInferenceSupport.ArgMaxMask(output, out var classCount);
        if (mask is null)
        {
            return Task.FromResult(NodeResult.Failure("分割模型输出维度无法识别，期望 (1,C,H,W) 或 (C,H,W)。"));
        }

        using var resizedMask = new Mat();
        Cv2.Resize(mask, resizedMask, new Size(bgr.Width, bgr.Height), 0, 0, InterpolationFlags.Nearest);

        var total = Math.Max(1, resizedMask.Width * resizedMask.Height);
        var counts = new int[Math.Max(1, classCount)];
        for (var k = 0; k < counts.Length; k++)
        {
            if (k == 0 && classCount == 1)
            {
                counts[k] = total - Cv2.CountNonZero(resizedMask);
                continue;
            }

            using var cmp = new Mat();
            Cv2.Compare(resizedMask, new Scalar(k), cmp, CmpType.EQ);
            counts[k] = Cv2.CountNonZero(cmp);
        }

        var foreground = total - counts[0];
        var foregroundRatio = foreground / (double)total;
        var dominant = 0;
        for (var k = 1; k < counts.Length; k++)
        {
            if (counts[k] > counts[dominant])
            {
                dominant = k;
            }
        }

        var details = JsonSerializer.Serialize(new
        {
            classes = counts.Select((count, index) => new
            {
                index,
                ratio = count / (double)total
            }),
            dominant,
            foregroundRatio
        });

        var annotated = bgr.Clone();
        if (draw)
        {
            using var overlay = bgr.Clone();
            if (classIndex >= 0)
            {
                using var cmp = new Mat();
                Cv2.Compare(resizedMask, new Scalar(classIndex), cmp, CmpType.EQ);
                overlay.SetTo(OnnxInferenceSupport.PaletteColor(classIndex), cmp);
            }
            else
            {
                for (var k = 1; k < counts.Length; k++)
                {
                    using var cmp = new Mat();
                    Cv2.Compare(resizedMask, new Scalar(k), cmp, CmpType.EQ);
                    overlay.SetTo(OnnxInferenceSupport.PaletteColor(k), cmp);
                }
            }

            Cv2.AddWeighted(bgr, 1 - alpha, overlay, alpha, 0, annotated);

            var label = $"SEG fg={foregroundRatio:P1} class={dominant}";
            Cv2.Rectangle(annotated, new Rect(8, 8, 250, 34), new Scalar(28, 28, 28), -1);
            Cv2.PutText(annotated, label, new Point(16, 32), HersheyFonts.HersheyPlain, 0.8,
                new Scalar(235, 235, 235), 1, LineTypes.AntiAlias);
        }

        var passed = foregroundRatio >= minRatio ? 1d : 0d;
        var payload = Wrap(annotated);
        var maskPayload = Wrap(resizedMask.Clone());
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["ClassCount"] = counts.Length,
            ["DominantClass"] = dominant,
            ["ForegroundRatio"] = foregroundRatio,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Mask"] = maskPayload,
                ["ClassCount"] = (double)counts.Length,
                ["DominantClass"] = (double)dominant,
                ["ForegroundRatio"] = foregroundRatio,
                ["Details"] = details,
                ["Passed"] = passed
            },
            payload,
            metrics));
    }
}