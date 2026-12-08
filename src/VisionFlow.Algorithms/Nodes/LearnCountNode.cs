using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 学习计数：从样本图（可来自文件夹中的多张样本）学习目标外观，
/// 在 ROI 内做模板匹配并用重叠抑制拆分多个实例，输出数量与中心坐标。
/// </summary>
[AlgorithmNode("vision.count")]
public sealed class LearnCountNode : AlgorithmNodeBase
{
    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.count",
        DisplayName = "学习计数",
        Category = "边缘学习",
        Description = "用一张或多张样本模板在 ROI 内匹配多个目标，通过重叠抑制输出实例数量。",
        Icon = "Counter",
        AccentColor = "#26A69A",
        SupportsRoi = true,
        SupportsTemplate = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Count", "目标数量", "Number"),
            new("Scores", "实例得分", "Text"),
            new("Centers", "中心坐标", "Text"),
            new("BestScore", "最高得分", "Number"),
            new("Passed", "是否合格", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Folder("SampleFolder", "样本文件夹", "文件夹内的图片都会作为目标样本。"),
            ParameterDefinition.File("TemplatePath", "样本模板", "也可以只使用一张学习模板。"),
            ParameterDefinition.Choice("MatchMode", "模板模式", new[] { "单模板", "多模板" }, "多模板"),
            ParameterDefinition.Multiline("TemplateGroup", "样本模板列表", string.Empty,
                "每行一个样本图片路径；点击“学习模板”会自动追加新文件，不覆盖已有模板。"),
            ParameterDefinition.Number("MinScore", "最低得分", 0.6, 0, 1, 0.01),
            ParameterDefinition.Number("MaxOverlap", "最大重叠率", 0.3, 0, 1, 0.05,
                "实例框交并比超过该值时视为重复目标。"),
            ParameterDefinition.Integer("MinCount", "最少数量", 0, 0, 100000, 1),
            ParameterDefinition.Integer("MaxCount", "最多数量", 1000, 1, 100000, 1),
            ParameterDefinition.Boolean("Draw", "绘制结果", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var templates = LoadTemplates(context);
        if (templates.Count == 0)
        {
            return Task.FromResult(Fail("没有可用样本，请选择样本文件夹或学习一张模板。"));
        }

        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var sourceGray = EnsureGray(roi.Image);

        var minScore = context.Parameters.GetDouble("MinScore", 0.6);
        var maxOverlap = Math.Clamp(context.Parameters.GetDouble("MaxOverlap", 0.3), 0, 1);
        var maxCount = Math.Clamp(context.Parameters.GetInt("MaxCount", 1000), 1, 100000);

        context.Report(0.15);

        var accepted = new List<Instance>();
        foreach (var template in templates)
        {
            if (template.Width > sourceGray.Width || template.Height > sourceGray.Height)
            {
                continue;
            }

            using var result = new Mat();
            Cv2.MatchTemplate(sourceGray, template, result, TemplateMatchModes.CCoeffNormed);

            while (accepted.Count < maxCount)
            {
                Cv2.MinMaxLoc(result, out _, out var maxValue, out _, out var maxLocation);
                if (maxValue < minScore)
                {
                    break;
                }

                var candidate = new Rect(maxLocation.X, maxLocation.Y, template.Width, template.Height);
                if (!accepted.Any(item => Overlap(item.Rect, candidate) > maxOverlap))
                {
                    accepted.Add(new Instance { Rect = candidate, Score = maxValue });
                }

                var suppress = new Rect(
                    Math.Max(0, maxLocation.X),
                    Math.Max(0, maxLocation.Y),
                    Math.Min(template.Width, result.Width - maxLocation.X),
                    Math.Min(template.Height, result.Height - maxLocation.Y));

                if (suppress.Width <= 0 || suppress.Height <= 0)
                {
                    break;
                }

                Cv2.Rectangle(result, suppress, Scalar.All(-1), -1);
            }
        }

        foreach (var template in templates)
        {
            template.Dispose();
        }

        accepted = accepted.OrderByDescending(item => item.Score).Take(maxCount).ToList();

        var minCount = context.Parameters.GetInt("MinCount", 0);
        var passed = accepted.Count >= minCount && accepted.Count <= maxCount ? 1d : 0d;

        var annotated = EnsureBgr(roi.Image);
        if (context.Parameters.GetBool("Draw", true))
        {
            foreach (var item in accepted)
            {
                Cv2.Rectangle(annotated, item.Rect, new Scalar(0, 220, 255), 2, LineTypes.AntiAlias);
                Cv2.PutText(annotated, $"{item.Score:0.##}",
                    new Point(item.Rect.X, Math.Max(14, item.Rect.Y - 4)), HersheyFonts.HersheyPlain, 0.6,
                    new Scalar(0, 220, 255), 1, LineTypes.AntiAlias);
            }

            Cv2.PutText(annotated, $"COUNT {accepted.Count}", new Point(12, 28), HersheyFonts.HersheyPlain, 1.0,
                passed > 0 ? new Scalar(80, 230, 120) : new Scalar(60, 60, 235), 2, LineTypes.AntiAlias);
        }

        var centers = accepted.Select(item => new
        {
            x = roi.Rect.X + item.Rect.X + item.Rect.Width / 2,
            y = roi.Rect.Y + item.Rect.Y + item.Rect.Height / 2,
            score = item.Score
        }).ToArray();

        var details = JsonSerializer.Serialize(centers);
        var scoreText = string.Join(", ", accepted.Select(item => item.Score.ToString("0.###")));
        var centerText = string.Join("; ", centers.Select(item => $"{item.x},{item.y}"));
        var bestScore = accepted.Count == 0 ? 0 : accepted.Max(item => item.Score);

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Count"] = accepted.Count,
            ["BestScore"] = bestScore,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Count"] = (double)accepted.Count,
                ["Scores"] = scoreText,
                ["Centers"] = $"{centerText} | {details}",
                ["BestScore"] = bestScore,
                ["Passed"] = passed
            },
            payload,
            metrics));
    }

    private static List<Mat> LoadTemplates(NodeExecutionContext context)
    {
        var templates = new List<Mat>();

        var folder = context.Parameters.GetString("SampleFolder").Trim();
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder)
                         .Where(path => ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                         .Take(200))
            {
                var image = Cv2.ImRead(file, ImreadModes.Grayscale);
                if (!image.Empty())
                {
                    templates.Add(image);
                }
                else
                {
                    image.Dispose();
                }
            }
        }

        var path = context.Parameters.GetString("TemplatePath").Trim();
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            var image = Cv2.ImRead(path, ImreadModes.Grayscale);
            if (!image.Empty())
            {
                templates.Add(image);
            }
            else
            {
                image.Dispose();
            }
        }

        if (context.Parameters.GetString("MatchMode", "多模板").Contains("多", StringComparison.Ordinal))
        {
            foreach (var line in context.Parameters.GetString("TemplateGroup")
                         .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var groupPath = line.Trim();
                if (groupPath.Length == 0 || !File.Exists(groupPath)
                    || string.Equals(groupPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var image = Cv2.ImRead(groupPath, ImreadModes.Grayscale);
                if (!image.Empty())
                {
                    templates.Add(image);
                }
                else
                {
                    image.Dispose();
                }
            }
        }

        return templates;
    }

    private static double Overlap(Rect a, Rect b)
    {
        var x1 = Math.Max(a.X, b.X);
        var y1 = Math.Max(a.Y, b.Y);
        var x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        var y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        var intersectionArea = Math.Max(0, x2 - x1) * (double)Math.Max(0, y2 - y1);
        var union = a.Width * (double)a.Height + b.Width * (double)b.Height - intersectionArea;
        return union <= 0 ? 0 : intersectionArea / union;
    }

    private sealed class Instance
    {
        public Rect Rect { get; init; }

        public double Score { get; init; }
    }
}