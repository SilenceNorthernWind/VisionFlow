using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 目标分类：加载分类 .onnx，对 ROI 图像做一次前向推理，输出类别、置信度与 TopK 结果。
/// 可用于良品/不良品判定、物料类别识别与后续条件分支。
/// </summary>
[AlgorithmNode("ai.classify")]
public sealed class AiClassificationNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "ai.classify",
        DisplayName = "目标分类",
        Category = "AI",
        Description = "对 ROI 图像执行 ONNX 分类推理，输出类别索引、类别名称、置信度与 TopK 排序。",
        Icon = "TagTextOutline",
        AccentColor = "#7E57C2",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "输入图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("ClassIndex", "类别索引", "Number"),
            new("ClassName", "类别名称", "Text"),
            new("Score", "置信度", "Number"),
            new("TopK", "TopK 明细", "Text"),
            new("Passed", "是否达标", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.OnnxModel("ModelPath", ".onnx 模型路径", "分类模型，输出一个类别维度的得分向量。"),
            ParameterDefinition.File("LabelPath", "类别名称文件", "文本文件|*.txt;*.names;*.labels|所有文件|*.*", "可选，每行一个类别名称，与模型输出顺序一致。"),
            ParameterDefinition.Integer("InputWidth", "输入宽度", 224, 16, 8192, 1, "px"),
            ParameterDefinition.Integer("InputHeight", "输入高度", 224, 16, 8192, 1, "px"),
            ParameterDefinition.Number("Scale", "像素缩放", 1d / 255d, 0.000001, 1000, 0.0001),
            ParameterDefinition.Text("Mean", "均值 (B,G,R)", "0,0,0"),
            ParameterDefinition.Boolean("SwapRB", "交换 R/B 通道", false),
            ParameterDefinition.Boolean("Letterbox", "等比填充", true),
            ParameterDefinition.Boolean("ApplySoftmax", "应用 Softmax", true, "模型已输出概率时关闭。"),
            ParameterDefinition.Text("OutputName", "输出层名称", string.Empty, "留空使用模型默认输出层。"),
            ParameterDefinition.Integer("TopK", "TopK 数量", 5, 1, 1000, 1),
            ParameterDefinition.Number("MinScore", "置信度下限", 0.5, 0, 1, 0.01),
            ParameterDefinition.Boolean("Draw", "绘制结果", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var modelPath = context.Parameters.GetString("ModelPath");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            return Task.FromResult(NodeResult.Failure(".onnx 模型不存在，请在属性面板中选择分类模型。", modelPath));
        }

        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var bgr = DnnModelSupport.EnsureBgr(roi.Image);

        var width = Math.Clamp(context.Parameters.GetInt("InputWidth", 224), 16, 8192);
        var height = Math.Clamp(context.Parameters.GetInt("InputHeight", 224), 16, 8192);
        var scale = context.Parameters.GetDouble("Scale", 1d / 255d);
        var mean = DnnModelSupport.ParseMean(context.Parameters.GetString("Mean", "0,0,0"));
        var swapRb = context.Parameters.GetBool("SwapRB", false);
        var letterbox = context.Parameters.GetBool("Letterbox", true);
        var outputName = context.Parameters.GetString("OutputName");
        var applySoftmax = context.Parameters.GetBool("ApplySoftmax", true);
        var topK = Math.Clamp(context.Parameters.GetInt("TopK", 5), 1, 1000);
        var minScore = Math.Clamp(context.Parameters.GetDouble("MinScore", 0.5), 0, 1);
        var draw = context.Parameters.GetBool("Draw", true);

        context.Report(0.15, "正在加载模型");

        var model = OnnxSessionCache.Acquire(modelPath);
        (width, height) = model.ResolveInputSize(width, height);

        var input = OnnxInferenceSupport.CreateInput(bgr, width, height, scale, mean, swapRb, letterbox,
            out _, out _, out _);

        context.Report(0.5, "正在推理");

        var outputs = model.Run(input, outputName);
        var values = OnnxInferenceSupport.Flatten(OnnxModelHandle.First(outputs, outputName));
        if (values.Length == 0)
        {
            return Task.FromResult(NodeResult.Failure("分类模型没有返回有效数值。"));
        }

        var labels = OnnxInferenceSupport.LoadLabels(context.Parameters.GetString("LabelPath"));
        var classCount = labels.Length > 0 && labels.Length <= values.Length ? labels.Length : values.Length;
        var scores = applySoftmax
            ? OnnxInferenceSupport.Softmax(values, 0, classCount)
            : values.Take(classCount).ToArray();

        var ranked = scores
            .Select((score, index) => (Score: (double)score, Index: index))
            .OrderByDescending(item => item.Score)
            .ToList();

        context.Report(0.85, "正在整理结果");

        var best = ranked[0];
        var className = OnnxInferenceSupport.LabelOf(labels, best.Index);
        var passed = best.Score >= minScore ? 1d : 0d;
        var topText = string.Join(", ",
            ranked.Take(topK).Select(item => $"{OnnxInferenceSupport.LabelOf(labels, item.Index)}:{item.Score:0.####}"));

        var annotated = bgr.Clone();
        if (draw)
        {
            var label = $"{(passed > 0 ? "PASS" : "NG")} {DnnModelSupport.AsciiLabel(className)} {best.Score:0.###}";
            var boxWidth = Math.Clamp(12 + label.Length * 11, 120, Math.Max(120, annotated.Width - 16));
            Cv2.Rectangle(annotated, new Rect(8, 8, boxWidth, 34), new Scalar(28, 28, 28), -1);
            Cv2.PutText(annotated, label, new Point(16, 32), HersheyFonts.HersheyPlain, 0.9,
                passed > 0 ? new Scalar(80, 230, 120) : new Scalar(60, 60, 235), 1, LineTypes.AntiAlias);
        }

        var details = JsonSerializer.Serialize(new
        {
            className,
            index = best.Index,
            score = best.Score,
            top = ranked.Take(topK).Select(item => new
            {
                name = OnnxInferenceSupport.LabelOf(labels, item.Index),
                index = item.Index,
                score = item.Score
            })
        });

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["ClassIndex"] = best.Index,
            ["Score"] = best.Score,
            ["Passed"] = passed,
            ["ClassCount"] = classCount
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["ClassIndex"] = (double)best.Index,
                ["ClassName"] = className,
                ["Score"] = best.Score,
                ["TopK"] = $"{topText} | {details}",
                ["Passed"] = passed
            },
            payload,
            metrics));
    }
}