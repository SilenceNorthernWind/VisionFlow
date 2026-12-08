using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 有无检测：用一张样本图做模板匹配，判定 ROI 内是否存在目标，
/// 适合装配到位、标签有无、零件漏装等二元判定场景。
/// </summary>
[AlgorithmNode("vision.presence")]
public sealed class PresenceNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.presence",
        DisplayName = "有无检测",
        Category = "边缘学习",
        Description = "模板匹配判定 ROI 内目标是否存在，输出匹配得分与是否合格。",
        Icon = "CheckCircleOutline",
        AccentColor = "#43A047",
        SupportsRoi = true,
        SupportsTemplate = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Score", "匹配得分", "Number"),
            new("Present", "是否存在", "Number"),
            new("X", "X 坐标", "Number"),
            new("Y", "Y 坐标", "Number"),
            new("Passed", "是否合格", "Number"),
            new("Details", "检测明细", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.File("TemplatePath", "样本模板", "点击“学习模板”把当前 ROI 保存为样本。"),
            ParameterDefinition.Choice("MatchMode", "模板模式", new[] { "单模板", "多模板" }, "单模板",
                "多模板会逐一比较主模板与列表中的模板，取最高得分。"),
            ParameterDefinition.Multiline("TemplateGroup", "多模板列表", string.Empty,
                "每行一个样本图片路径；点击“学习模板”会自动追加新文件。"),
            ParameterDefinition.Number("MinScore", "存在得分阈值", 0.6, 0, 1, 0.01),
            ParameterDefinition.Boolean("ExpectedPresent", "期望存在", true,
                "期望存在时检出不通过；期望不存在时检出通过。"),
            ParameterDefinition.Boolean("Draw", "绘制结果", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var templatePaths = ResolveTemplatePaths(context.Parameters);
        if (templatePaths.Count == 0)
        {
            return Task.FromResult(Fail("请先点击“学习模板”或选择有效的样本模板。"));
        }

        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var sourceGray = EnsureGray(roi.Image);

        var maxValue = -1d;
        var maxLocation = new Point();
        var bestSize = new Size(0, 0);
        string? bestTemplate = null;

        context.Report(0.3);
        foreach (var templatePath in templatePaths)
        {
            using var template = Cv2.ImRead(templatePath, ImreadModes.Grayscale);
            if (template.Empty())
            {
                continue;
            }

            if (template.Width > sourceGray.Width || template.Height > sourceGray.Height)
            {
                continue;
            }

            using var result = new Mat();
            Cv2.MatchTemplate(sourceGray, template, result, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(result, out _, out var score, out _, out var location);

            if (score > maxValue)
            {
                maxValue = score;
                maxLocation = location;
                bestSize = template.Size();
                bestTemplate = templatePath;
            }
        }

        if (bestTemplate is null)
        {
            return Task.FromResult(Fail("样本模板读取失败，或所有模板尺寸都大于 ROI 图像。"));
        }

        var minScore = context.Parameters.GetDouble("MinScore", 0.6);
        var present = maxValue >= minScore;
        var expected = context.Parameters.GetBool("ExpectedPresent", true);
        var passed = present == expected ? 1d : 0d;
        var point = roi.Map(maxLocation);

        var annotated = EnsureBgr(roi.Image);
        if (context.Parameters.GetBool("Draw", true))
        {
            var rect = new Rect(maxLocation.X, maxLocation.Y, bestSize.Width, bestSize.Height);
            var color = passed > 0 ? new Scalar(80, 230, 120) : new Scalar(60, 60, 235);
            Cv2.Rectangle(annotated, rect, color, 2, LineTypes.AntiAlias);
            Cv2.PutText(annotated, $"{(present ? "PRESENT" : "ABSENT")} {maxValue:0.###}",
                new Point(rect.X, Math.Max(16, rect.Y - 8)), HersheyFonts.HersheyPlain, 0.8, color, 1,
                LineTypes.AntiAlias);
        }

        var details = JsonSerializer.Serialize(new
        {
            present,
            expected,
            score = maxValue,
            x = point.X,
            y = point.Y,
            width = bestSize.Width,
            height = bestSize.Height,
            template = bestTemplate
        });

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Score"] = maxValue,
            ["Present"] = present ? 1 : 0,
            ["X"] = point.X,
            ["Y"] = point.Y,
            ["Templates"] = templatePaths.Count,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Score"] = maxValue,
                ["Present"] = present ? 1d : 0d,
                ["X"] = (double)point.X,
                ["Y"] = (double)point.Y,
                ["Passed"] = passed,
                ["Details"] = details
            },
            payload,
            metrics));
    }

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