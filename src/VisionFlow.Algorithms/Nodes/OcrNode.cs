using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 字符识别：先用形态学梯度定位文字区域，再调用 OCR 引擎识别文本。
/// 支持 Windows 内置 OCR、外部命令，以及 ONNX 单字分类模型（字符表 + 字符切分）。
/// 输出文本、区域与识别分数，可继续参与字符串处理、条件分支和通信输出。
/// </summary>
[AlgorithmNode("vision.ocr")]
public sealed class OcrNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.ocr",
        DisplayName = "字符识别",
        Category = "识别",
        Description = "定位图像中的文字并识别内容，输出文本、区域与识别分数。支持 Windows OCR、外部命令或 ONNX 字符模型。",
        Icon = "TextRecognition",
        AccentColor = "#5C6BC0",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("TextData", "文本对象", "TextData"),
            new("Text", "识别文本", "Text"),
            new("Score", "识别分数", "Number"),
            new("RegionCount", "文本区域数", "Number"),
            new("Regions", "区域明细", "Text"),
            new("Passed", "是否识别到文本", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("OcrMode", "识别方式",
                OcrSupport.Modes.Select(m => m.Name), OcrSupport.ModeAuto,
                "自动：优先外部命令，其次 PaddleOCR，再其次 ONNX 字符模型，最后 Windows OCR。"),
            ParameterDefinition.Choice("Language", "语言", new[] { "自动", "中文", "英文" }, "自动"),
            ParameterDefinition.Text("OcrCommand", "外部 OCR 命令", "",
                "可选。支持 {image} 占位符，命令的标准输出作为识别文本，例如：tesseract {image} stdout -l chi_sim"),
            ParameterDefinition.OnnxModel("DetModelPath", "PaddleOCR 检测模型", "可选。ch_PP-OCRv4_det_infer.onnx，留空时直接用文字区域检测结果。"),
            ParameterDefinition.OnnxModel("ClsModelPath", "PaddleOCR 方向模型", "可选。ch_ppocr_mobile_v2.0_cls_infer.onnx，判断文本行是否 180° 翻转。"),
            ParameterDefinition.OnnxModel("RecModelPath", "PaddleOCR 识别模型", "ch_PP-OCRv4_rec_infer.onnx，PaddleOCR 模式的必需模型。"),
            ParameterDefinition.File("DictPath", "PaddleOCR 字典", "文本文件|*.txt|所有文件|*.*", "可选。留空使用内置 ppocr_keys_v1 字典。"),
            ParameterDefinition.Integer("DetInputSize", "检测输入边长", 960, 32, 2048, 32, "px",
                "检测模型的最长边。文字很小时可调大（如 1280），速度会变慢。"),
            ParameterDefinition.Number("DetThreshold", "检测概率阈值", 0.3, 0.05, 0.95, 0.05),
            ParameterDefinition.Integer("RecInputHeight", "识别输入高", 48, 16, 128, 16, "px"),
            ParameterDefinition.Integer("RecInputWidth", "识别最大宽", 0, 0, 4096, 32, "px",
                "0 表示按文字行长宽比自适应；填正数时超过该宽度的长行会被压缩，可能影响识别率。"),
            ParameterDefinition.OnnxModel("ModelPath", "ONNX 字符模型", "单字分类模型（.onnx），配合字符表使用。"),
            ParameterDefinition.File("CharsetPath", "字符表文件", "每行一个字符，顺序与模型输出索引一致。"),
            ParameterDefinition.Integer("ModelInputWidth", "模型输入宽", 32, 8, 1024, 1, "px"),
            ParameterDefinition.Integer("ModelInputHeight", "模型输入高", 32, 8, 1024, 1, "px"),
            ParameterDefinition.Number("ModelScale", "模型像素缩放", 1d / 255d, 0.000001, 1000, 0.0001),
            ParameterDefinition.Text("ModelMean", "模型均值", "0.5", "单值或 B,G,R 三值。"),
            ParameterDefinition.Integer("BlankIndex", "空白类别索引", -1, -1, 10000, 1, null, "模型包含 CTC 空白类别时填写，-1 表示没有。"),
            ParameterDefinition.Number("MinCharScore", "单字最低分数", 0.2, 0, 1, 0.01),
            ParameterDefinition.Number("MinArea", "最小文字面积", 60, 0, 1_000_000, 10, "px²"),
            ParameterDefinition.Number("RegionPadding", "区域外扩", 3, 0, 40, 1, "px"),
            ParameterDefinition.Number("MinScore", "最低识别分数", 0.1, 0, 1, 0.01),
            ParameterDefinition.Boolean("Draw", "绘制区域", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);

        context.Report(0.1);
        var outcome = OcrSupport.Recognize(context, roi.Image, rect => roi.Map(rect));

        var annotated = EnsureBgr(roi.Image);
        if (context.Parameters.GetBool("Draw", true))
        {
            foreach (var region in outcome.LocalRegions)
            {
                Cv2.Rectangle(annotated, region, new Scalar(255, 180, 60), 1, LineTypes.AntiAlias);
            }
        }

        context.Report(0.9);

        var minScore = context.Parameters.GetDouble("MinScore", 0.1);
        var passed = outcome.Score >= minScore && !string.IsNullOrWhiteSpace(outcome.Text) ? 1d : 0d;

        var regionsJson = JsonSerializer.Serialize(outcome.Regions.Select(r => new
        {
            x = r.Rect.X,
            y = r.Rect.Y,
            width = r.Rect.Width,
            height = r.Rect.Height,
            text = r.Text,
            score = r.Score
        }));

        var payload = Wrap(annotated);
        var textData = new TextData
        {
            Text = outcome.Text,
            Score = outcome.Score,
            RegionCount = outcome.Regions.Count,
            Passed = passed > 0,
            Regions = outcome.Regions.Select(r => new TextRegionData
            {
                X = r.Rect.X,
                Y = r.Rect.Y,
                Width = r.Rect.Width,
                Height = r.Rect.Height,
                Text = r.Text,
                Score = r.Score
            }).ToArray(),
            SourceNodeId = context.Node.Id,
            SourceNodeName = context.Node.Name
        };
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["RegionCount"] = outcome.LocalRegions.Count,
            ["TextLength"] = outcome.Text.Length,
            ["Score"] = outcome.Score,
            ["Passed"] = passed,
            ["OcrAvailable"] = string.IsNullOrWhiteSpace(outcome.Text) && outcome.Errors.Count > 0 ? 0 : 1
        };
        roi.AddMetrics(metrics);

        var result = NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["TextData"] = textData,
                ["Text"] = outcome.Text,
                ["Score"] = outcome.Score,
                ["RegionCount"] = outcome.LocalRegions.Count,
                ["Regions"] = regionsJson,
                ["Passed"] = passed
            },
            payload,
            metrics);

        if (outcome.Errors.Count > 0)
        {
            result.Details = string.Join("\n", outcome.Errors.Distinct());
        }

        return Task.FromResult(result);
    }
}