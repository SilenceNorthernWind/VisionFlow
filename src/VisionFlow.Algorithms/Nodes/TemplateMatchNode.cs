using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>模板匹配：在输入图像中寻找模板，输出得分与左上角坐标。</summary>
[AlgorithmNode("vision.template")]
public sealed class TemplateMatchNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.template",
        DisplayName = "模板匹配",
        Category = "定位",
        Description = "归一化互相关模板匹配，输出最佳匹配位置与得分。",
        Icon = "CrosshairsGps",
        AccentColor = "#29B6F6",
        SupportsRoi = true,
        SupportsTemplate = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Score", "得分", "Number"),
            new("X", "X 坐标", "Number"),
            new("Y", "Y 坐标", "Number"),
            new("Template", "命中模板", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.File("TemplatePath", "模板路径", "点击“学习模板”把当前 ROI 保存为新模板。"),
            ParameterDefinition.Choice("MatchMode", "模板模式", new[] { "单模板", "多模板" }, "单模板",
                "多模板会逐一匹配主模板与列表中的模板，取最高分。"),
            ParameterDefinition.Multiline("TemplateGroup", "多模板列表", string.Empty,
                "每行一个模板图片路径；点击“学习模板”会自动追加新文件，不覆盖已有模板。"),
            ParameterDefinition.Number("MinScore", "最低得分", 0.6, 0, 1, 0.01),
            ParameterDefinition.Boolean("Draw", "绘制结果", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);

        var templatePaths = ResolveTemplatePaths(context.Parameters);
        if (templatePaths.Count == 0)
        {
            return Task.FromResult(Fail("请配置有效的模板图片路径，或在属性面板点击“学习模板”。"));
        }

        using var sourceBgr = EnsureBgr(roi.Image);
        var bestScore = -1d;
        var bestLocation = new Point();
        var bestSize = new Size(0, 0);
        string? bestTemplate = null;
        var processed = 0;

        context.Report(0.15);
        foreach (var templatePath in templatePaths)
        {
            using var template = Cv2.ImRead(templatePath, ImreadModes.Color);
            if (template.Empty())
            {
                continue;
            }

            using var templateBgr = EnsureBgr(template);
            if (templateBgr.Width > sourceBgr.Width || templateBgr.Height > sourceBgr.Height)
            {
                continue;
            }

            using var result = new Mat();
            Cv2.MatchTemplate(sourceBgr, templateBgr, result, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(result, out _, out var maxValue, out _, out var maxLocation);

            if (maxValue > bestScore)
            {
                bestScore = maxValue;
                bestLocation = maxLocation;
                bestSize = templateBgr.Size();
                bestTemplate = templatePath;
            }

            processed++;
        }

        if (bestTemplate is null)
        {
            return Task.FromResult(Fail("模板读取失败，或所有模板尺寸都大于输入图像。"));
        }

        var minScore = context.Parameters.GetDouble("MinScore", 0.6);
        var annotated = sourceBgr.Clone();
        var draw = context.Parameters.GetBool("Draw", true);

        if (draw && bestScore >= minScore)
        {
            var rect = new Rect(bestLocation.X, bestLocation.Y, bestSize.Width, bestSize.Height);
            Cv2.Rectangle(annotated, rect, new Scalar(0, 230, 255), 2, LineTypes.AntiAlias);
            Cv2.PutText(annotated, $"score={bestScore:0.000}", new Point(rect.X, Math.Max(16, rect.Y - 8)),
                HersheyFonts.HersheyPlain, 0.8, new Scalar(0, 230, 255), 1, LineTypes.AntiAlias);
        }

        var payload = Wrap(annotated);
        context.Report(1);

        // X/Y 是“原图坐标”，启用 ROI 时补回偏移。
        var matchPoint = roi.Map(bestLocation);

        var metrics = new Dictionary<string, double>
        {
            ["Score"] = bestScore,
            ["X"] = matchPoint.X,
            ["Y"] = matchPoint.Y,
            ["Templates"] = templatePaths.Count,
            ["Passed"] = bestScore >= minScore ? 1 : 0
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["Score"] = bestScore,
                ["X"] = matchPoint.X,
                ["Y"] = matchPoint.Y,
                ["Template"] = bestTemplate
            },
            payload,
            metrics));
    }

    /// <summary>单模板只用主模板；多模板合并 TemplateGroup 后逐一匹配。</summary>
    private static List<string> ResolveTemplatePaths(NodeParameters parameters)
    {
        var result = new List<string>();
        void Add(string? path)
        {
            var trimmed = (path ?? string.Empty).Trim();
            if (trimmed.Length > 0 && File.Exists(trimmed)
                && !result.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(trimmed);
            }
        }

        var primary = parameters.GetString("TemplatePath").Trim();
        if (parameters.GetString("MatchMode", "单模板").Contains("多", StringComparison.Ordinal))
        {
            foreach (var line in parameters.GetString("TemplateGroup", string.Empty)
                         .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                Add(line);
            }
        }

        Add(primary);
        return result;
    }
}
