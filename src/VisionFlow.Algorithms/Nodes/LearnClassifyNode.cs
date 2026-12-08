using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 多类别分类（边缘学习）：样本文件夹下按子目录名作为类别名，
/// 每个类别放若干张样例图，运行时用模板匹配相似度做最近类判定，无需训练框架。
/// </summary>
[AlgorithmNode("vision.classify")]
public sealed class LearnClassifyNode : AlgorithmNodeBase
{
    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.classify",
        DisplayName = "多类别分类",
        Category = "边缘学习",
        Description = "按样本文件夹的子目录名学习类别，用样例匹配得分输出类别、置信度与类别余量。",
        Icon = "FolderMultipleImage",
        AccentColor = "#26A69A",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("ClassName", "类别名称", "Text"),
            new("Score", "置信度", "Number"),
            new("SecondScore", "次优得分", "Number"),
            new("Margin", "类别余量", "Number"),
            new("TopK", "类别排序", "Text"),
            new("Passed", "是否达标", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Folder("SampleFolder", "样本文件夹", "每个子目录代表一个类别，目录内放样例图片。"),
            ParameterDefinition.Integer("MaxSamplesPerClass", "每类最多样本数", 50, 1, 500, 1),
            ParameterDefinition.Number("MinScore", "最低置信度", 0.5, 0, 1, 0.01),
            ParameterDefinition.Number("MinMargin", "最小类别余量", 0, 0, 1, 0.01,
                "最高分与次高分的最小差值，用于拒绝模棱两可的样本。"),
            ParameterDefinition.Boolean("Draw", "绘制结果", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var folder = context.Parameters.GetString("SampleFolder").Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return Task.FromResult(Fail("样本文件夹不存在，请选择按类别分目录的样本根目录。"));
        }

        var maxPerClass = Math.Clamp(context.Parameters.GetInt("MaxSamplesPerClass", 50), 1, 500);
        var samples = LoadSamples(folder, maxPerClass);
        if (samples.Count == 0)
        {
            return Task.FromResult(Fail("样本文件夹中没有可用图片，请按“根目录/类别名/*.png”组织样本。"));
        }

        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var sourceGray = EnsureGray(roi.Image);

        context.Report(0.2);

        var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in samples)
        {
            var best = 0d;
            foreach (var sample in pair.Value)
            {
                if (sample.Width > sourceGray.Width || sample.Height > sourceGray.Height)
                {
                    continue;
                }

                using var result = new Mat();
                Cv2.MatchTemplate(sourceGray, sample, result, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(result, out _, out var maxValue, out _, out _);
                best = Math.Max(best, maxValue);
            }

            scores[pair.Key] = best;
        }

        foreach (var pair in samples)
        {
            foreach (var sample in pair.Value)
            {
                sample.Dispose();
            }
        }

        var ranked = scores.OrderByDescending(pair => pair.Value).ToList();
        if (ranked.Count == 0)
        {
            return Task.FromResult(NodeResult.Failure("样本尺寸都大于 ROI 图像，无法匹配。"));
        }

        var bestClass = ranked[0].Key;
        var bestScore = ranked[0].Value;
        var secondScore = ranked.Count > 1 ? ranked[1].Value : 0;
        var margin = bestScore - secondScore;
        var minScore = context.Parameters.GetDouble("MinScore", 0.5);
        var minMargin = context.Parameters.GetDouble("MinMargin", 0);
        var passed = bestScore >= minScore && margin >= minMargin ? 1d : 0d;

        var annotated = EnsureBgr(roi.Image);
        if (context.Parameters.GetBool("Draw", true))
        {
            var label = $"{(passed > 0 ? "PASS" : "NG")} {DnnModelSupport.AsciiLabel(bestClass)} {bestScore:0.###} m={margin:0.###}";
            var boxWidth = Math.Clamp(12 + label.Length * 9, 140, Math.Max(140, annotated.Width - 16));
            Cv2.Rectangle(annotated, new Rect(8, 8, boxWidth, 34), new Scalar(28, 28, 28), -1);
            Cv2.PutText(annotated, label, new Point(16, 32), HersheyFonts.HersheyPlain, 0.8,
                passed > 0 ? new Scalar(80, 230, 120) : new Scalar(60, 60, 235), 1, LineTypes.AntiAlias);
        }

        var topText = string.Join(", ", ranked.Select(pair => $"{pair.Key}:{pair.Value:0.###}"));
        var details = JsonSerializer.Serialize(ranked.Select(pair => new { name = pair.Key, score = pair.Value }));

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Score"] = bestScore,
            ["SecondScore"] = secondScore,
            ["Margin"] = margin,
            ["Passed"] = passed,
            ["ClassCount"] = ranked.Count
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["ClassName"] = bestClass,
                ["Score"] = bestScore,
                ["SecondScore"] = secondScore,
                ["Margin"] = margin,
                ["TopK"] = $"{topText} | {details}",
                ["Passed"] = passed
            },
            payload,
            metrics));
    }

    private static Dictionary<string, List<Mat>> LoadSamples(string folder, int maxPerClass)
    {
        var result = new Dictionary<string, List<Mat>>(StringComparer.OrdinalIgnoreCase);

        var directories = Directory.GetDirectories(folder);
        if (directories.Length > 0)
        {
            foreach (var directory in directories)
            {
                var name = Path.GetFileName(directory);
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var images = LoadImages(directory, maxPerClass);
                if (images.Count > 0)
                {
                    result[name] = images;
                }
            }

            return result;
        }

        foreach (var file in Directory.EnumerateFiles(folder)
                     .Where(path => ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var separator = name.IndexOfAny(new[] { '_', '-' });
            var className = separator > 0 ? name[..separator] : name;
            if (string.IsNullOrWhiteSpace(className))
            {
                continue;
            }

            if (!result.TryGetValue(className, out var list))
            {
                list = new List<Mat>();
                result[className] = list;
            }

            if (list.Count >= maxPerClass)
            {
                continue;
            }

            var image = Cv2.ImRead(file, ImreadModes.Grayscale);
            if (!image.Empty())
            {
                list.Add(image);
            }
            else
            {
                image.Dispose();
            }
        }

        return result;
    }

    private static List<Mat> LoadImages(string directory, int maxPerClass)
    {
        var images = new List<Mat>();
        foreach (var file in Directory.EnumerateFiles(directory)
                     .Where(path => ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                     .Take(maxPerClass))
        {
            var image = Cv2.ImRead(file, ImreadModes.Grayscale);
            if (!image.Empty())
            {
                images.Add(image);
            }
            else
            {
                image.Dispose();
            }
        }

        return images;
    }
}