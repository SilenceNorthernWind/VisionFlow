using System.Globalization;
using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 字符缺陷检测：定位并识别文字，再与期望文本比对，输出漏字、多字、错字数量与位置。
/// 可用于铭牌、标签、包装文字、设备编号等场景；识别方式可选 Windows OCR、
/// 外部 OCR 命令或 ONNX 单字分类模型。
/// </summary>
[AlgorithmNode("vision.chardefect")]
public sealed class CharacterDefectNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.chardefect",
        DisplayName = "字符缺陷检测",
        Category = "识别",
        Description = "识别文字并与期望文本比对，统计漏字/多字/错字；支持 ONNX 字符模型与机器学习 OCR。",
        Icon = "TextBoxSearch",
        AccentColor = "#7986CB",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Expected", "期望文本", "Text", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Text", "识别文本", "Text"),
            new("Expected", "期望文本", "Text"),
            new("Score", "识别分数", "Number"),
            new("RegionCount", "文本区域数", "Number"),
            new("Regions", "区域明细", "Text"),
            new("DefectCount", "缺陷字符数", "Number"),
            new("Defects", "缺陷明细", "Text"),
            new("Passed", "是否合格", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("OcrMode", "识别方式",
                OcrSupport.Modes.Select(m => m.Name), OcrSupport.ModeAuto,
                "自动：优先外部命令，其次 PaddleOCR，再其次 ONNX 字符模型，最后 Windows OCR。"),
            ParameterDefinition.Choice("Language", "语言", new[] { "自动", "中文", "英文" }, "自动"),
            ParameterDefinition.Text("OcrCommand", "外部 OCR 命令", "",
                "可选。支持 {image} 占位符，例如：tesseract {image} stdout -l chi_sim"),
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
            ParameterDefinition.OnnxModel("ModelPath", "ONNX 字符模型", "单字分类模型（.onnx）；不载入时使用 Windows OCR/外部命令。"),
            ParameterDefinition.File("CharsetPath", "字符表文件", "每行一个字符，顺序与模型输出索引一致。"),
            ParameterDefinition.Integer("ModelInputWidth", "模型输入宽", 32, 8, 1024, 1, "px"),
            ParameterDefinition.Integer("ModelInputHeight", "模型输入高", 32, 8, 1024, 1, "px"),
            ParameterDefinition.Number("ModelScale", "模型像素缩放", 1d / 255d, 0.000001, 1000, 0.0001),
            ParameterDefinition.Text("ModelMean", "模型均值", "0.5"),
            ParameterDefinition.Integer("BlankIndex", "空白类别索引", -1, -1, 10000, 1),
            ParameterDefinition.Number("MinCharScore", "单字最低分数", 0.2, 0, 1, 0.01),
            ParameterDefinition.Number("MinArea", "最小文字面积", 60, 0, 1_000_000, 10, "px²"),
            ParameterDefinition.Number("RegionPadding", "区域外扩", 3, 0, 40, 1, "px"),
            ParameterDefinition.Text("ExpectedText", "期望文本", "",
                "留空时只检查是否识别到文字；填写后按编辑距离判定漏字/多字/错字。"),
            ParameterDefinition.Choice("CompareMode", "比对方式",
                new[] { "严格", "忽略大小写", "忽略空格", "忽略大小写与空格" }, "忽略空格"),
            ParameterDefinition.Integer("MaxErrors", "最大允许差异", 0, 0, 10000, 1, "字"),
            ParameterDefinition.Number("MinScore", "最低识别分数", 0.1, 0, 1, 0.01),
            ParameterDefinition.Boolean("Draw", "绘制区域与文本", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);

        context.Report(0.1);
        var outcome = OcrSupport.Recognize(context, roi.Image, rect => roi.Map(rect));

        var expected = ResolveExpected(context);
        var compareMode = context.Parameters.GetString("CompareMode", "忽略空格");
        var ignoreCase = compareMode.Contains("大小写", StringComparison.Ordinal);
        var ignoreWhitespace = compareMode.Contains("空格", StringComparison.Ordinal);
        var maxErrors = Math.Max(0, context.Parameters.GetInt("MaxErrors", 0));

        var normalizedActual = OcrSupport.Normalize(outcome.Text, ignoreCase, ignoreWhitespace);
        var normalizedExpected = OcrSupport.Normalize(expected, ignoreCase, ignoreWhitespace);

        var distance = string.IsNullOrWhiteSpace(normalizedExpected)
            ? 0
            : OcrSupport.Levenshtein(normalizedActual, normalizedExpected);
        var differences = string.IsNullOrWhiteSpace(normalizedExpected)
            ? new List<string>()
            : OcrSupport.DescribeDifferences(outcome.Text, expected, ignoreCase, ignoreWhitespace);

        var minScore = context.Parameters.GetDouble("MinScore", 0.1);
        var hasText = !string.IsNullOrWhiteSpace(outcome.Text);
        var passed = hasText && outcome.Score >= minScore
            && (string.IsNullOrWhiteSpace(normalizedExpected) || distance <= maxErrors);

        var annotated = EnsureBgr(roi.Image);
        if (context.Parameters.GetBool("Draw", true))
        {
            foreach (var region in outcome.LocalRegions)
            {
                var color = new Scalar(255, 180, 60);
                Cv2.Rectangle(annotated, region, color, 1, LineTypes.AntiAlias);
            }

            var label = passed ? "PASS" : "NG";
            var labelColor = passed ? new Scalar(120, 220, 120) : new Scalar(80, 80, 255);
            Cv2.PutText(annotated, $"{label} distance={distance}", new Point(8, Math.Max(18, annotated.Height - 10)),
                HersheyFonts.HersheyPlain, 0.7, labelColor, 1, LineTypes.AntiAlias);
        }

        var regionJson = JsonSerializer.Serialize(outcome.Regions.Select(r => new
        {
            x = r.Rect.X,
            y = r.Rect.Y,
            width = r.Rect.Width,
            height = r.Rect.Height,
            text = r.Text,
            score = r.Score
        }));

        var defectText = differences.Count == 0
            ? (string.IsNullOrWhiteSpace(normalizedExpected)
                ? (hasText ? "未配置期望文本，仅检查识别结果" : "未识别到文字")
                : "识别文本与期望一致")
            : string.Join("；", differences);

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Distance"] = distance,
            ["DefectCount"] = differences.Count,
            ["RegionCount"] = outcome.LocalRegions.Count,
            ["Score"] = outcome.Score,
            ["Passed"] = passed ? 1 : 0
        };
        roi.AddMetrics(metrics);

        var result = NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["Text"] = outcome.Text,
                ["Expected"] = expected,
                ["Score"] = outcome.Score,
                ["RegionCount"] = outcome.LocalRegions.Count,
                ["Regions"] = regionJson,
                ["DefectCount"] = differences.Count,
                ["Defects"] = defectText,
                ["Passed"] = passed ? 1d : 0d
            },
            payload,
            metrics);

        if (outcome.Errors.Count > 0)
        {
            result.Details = string.Join("\n", outcome.Errors.Distinct());
        }

        return Task.FromResult(result);
    }

    private static string ResolveExpected(NodeExecutionContext context)
    {
        var input = context.GetInput("Expected");
        if (input is string text && !string.IsNullOrWhiteSpace(text))
        {
            return text.Trim();
        }

        if (input is not null and not string)
        {
            var converted = Convert.ToString(input, CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(converted)) return converted.Trim();
        }

        return context.Parameters.GetString("ExpectedText").Trim();
    }
}