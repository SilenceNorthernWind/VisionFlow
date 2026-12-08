using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace VisionFlow.Algorithms.Annotation;

/// <summary>按图像切分的统计结果。</summary>
public sealed class AnnotationSplitSummary
{
    public int Train { get; set; }

    public int Valid { get; set; }

    public int Test { get; set; }

    public int Total => Train + Valid + Test;
}

/// <summary>图级随机切分：同一张图的所有目标必然落在同一个 split。</summary>
public static class SplitPlanner
{
    public static AnnotationSplitSummary Assign(
        IList<AnnotationImage> images,
        double trainRatio,
        double validRatio,
        double testRatio,
        int seed = 42)
    {
        var summary = new AnnotationSplitSummary();
        if (images.Count == 0) return summary;

        var (train, valid, test) = NormalizeRatios(trainRatio, validRatio, testRatio);
        var total = images.Count;

        var validCount = (int)Math.Round(total * valid, MidpointRounding.AwayFromZero);
        var testCount = (int)Math.Round(total * test, MidpointRounding.AwayFromZero);
        if (validCount + testCount >= total) testCount = Math.Max(0, total - validCount - 1);
        if (validCount + testCount >= total) validCount = Math.Max(0, total - 1);
        var trainCount = Math.Max(0, total - validCount - testCount);

        var random = new Random(seed);
        var order = Enumerable.Range(0, total).ToArray();
        for (var i = order.Length - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }

        for (var i = 0; i < order.Length; i++)
        {
            var image = images[order[i]];
            if (i < trainCount)
            {
                image.Split = AnnotationSplit.Train;
                summary.Train++;
            }
            else if (i < trainCount + validCount)
            {
                image.Split = AnnotationSplit.Valid;
                summary.Valid++;
            }
            else
            {
                image.Split = AnnotationSplit.Test;
                summary.Test++;
            }
        }

        return summary;
    }

    public static AnnotationSplitSummary Assign(
        IList<AnnotationImage> images,
        AnnotationInferenceOptions options)
        => Assign(images, options.TrainRatio, options.ValidRatio, options.TestRatio, options.SplitSeed);

    private static (double Train, double Valid, double Test) NormalizeRatios(
        double train,
        double valid,
        double test)
    {
        train = Math.Max(0, train);
        valid = Math.Max(0, valid);
        test = Math.Max(0, test);
        var sum = train + valid + test;

        if (sum <= 0) return (0.7, 0.2, 0.1);

        return (train / sum, valid / sum, test / sum);
    }
}

/// <summary>导出结果：写入位置、数量与警告。</summary>
public sealed class AnnotationExportResult
{
    public string Format { get; set; } = string.Empty;

    public string OutputPath { get; set; } = string.Empty;

    public int Images { get; set; }

    public int Objects { get; set; }

    public AnnotationSplitSummary Split { get; set; } = new();

    public List<string> Warnings { get; } = new();

    public string Describe()
    {
        var text = $"{Format} · 图像 {Images} · 目标 {Objects} · train {Split.Train} / valid {Split.Valid} / test {Split.Test}";
        return Warnings.Count == 0 ? text : $"{text} · 警告 {Warnings.Count}";
    }
}

/// <summary>
/// 数据集导出器：
/// <list type="bullet">
/// <item>YOLO-seg：images/labels 下的 train/valid/test，多边形坐标按图像宽高归一化，附 data.yaml。</item>
/// <item>COCO：instances_{split}.json，字段完整，bbox 一律由多边形外接矩形生成。</item>
/// <item>CVAT：CVAT for images 1.1 XML，可直接导入 CVAT 继续人工精修。</item>
/// </list>
/// 所有目标类别都来自原始粗检结果；SAM 与人工精修只改边界，导出不重新分类。
/// </summary>
public static class AnnotationDatasetExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static AnnotationExportResult ExportYoloSeg(AnnotationProject project, string outputRoot, bool copyImages = true)
    {
        var result = new AnnotationExportResult { Format = "YOLO-seg", OutputPath = outputRoot };
        var splits = SplitPlanner.Assign(project.Images, project.Settings);

        foreach (var split in new[] { "train", "valid", "test" })
        {
            Directory.CreateDirectory(Path.Combine(outputRoot, "images", split));
            Directory.CreateDirectory(Path.Combine(outputRoot, "labels", split));
        }

        var names = BuildClassNames(project);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var image in project.Images)
        {
            var split = image.SplitText;
            var targetName = MakeUniqueName(image, used);

            if (!CopyImage(image, Path.Combine(outputRoot, "images", split, targetName), copyImages, result))
            {
                result.Warnings.Add($"图像不存在，已跳过：{image.Path}");
                continue;
            }

            result.Images++;
            var labelPath = Path.Combine(outputRoot, "labels", split,
                Path.GetFileNameWithoutExtension(targetName) + ".txt");
            var lines = new List<string>();

            foreach (var obj in image.Objects)
            {
                var polygon = CleanPolygon(obj.Polygon);
                if (polygon.Count < 3) continue;

                var classId = Math.Clamp(obj.ClassId, 0, Math.Max(0, names.Count - 1));
                var builder = new StringBuilder();
                builder.Append(classId.ToString(CultureInfo.InvariantCulture));
                foreach (var point in polygon)
                {
                    var x = Math.Clamp(point.X / Math.Max(1, image.Width), 0, 1);
                    var y = Math.Clamp(point.Y / Math.Max(1, image.Height), 0, 1);
                    builder.Append(' ')
                        .Append(x.ToString("0.######", CultureInfo.InvariantCulture))
                        .Append(' ')
                        .Append(y.ToString("0.######", CultureInfo.InvariantCulture));
                }

                lines.Add(builder.ToString());
                result.Objects++;
            }

            File.WriteAllLines(labelPath, lines, new UTF8Encoding(false));
        }

        result.Split = splits;
        File.WriteAllText(Path.Combine(outputRoot, "data.yaml"), BuildDataYaml(outputRoot, names), new UTF8Encoding(false));
        File.WriteAllLines(Path.Combine(outputRoot, "classes.txt"), names, new UTF8Encoding(false));
        return result;
    }

    public static AnnotationExportResult ExportCoco(AnnotationProject project, string outputRoot, bool copyImages = true)
    {
        var result = new AnnotationExportResult { Format = "COCO", OutputPath = outputRoot };
        var splits = SplitPlanner.Assign(project.Images, project.Settings);

        var annotationsDirectory = Path.Combine(outputRoot, "annotations");
        Directory.CreateDirectory(annotationsDirectory);
        foreach (var split in new[] { "train", "valid", "test" })
        {
            Directory.CreateDirectory(Path.Combine(outputRoot, "images", split));
        }

        var names = BuildClassNames(project);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exported = new List<(AnnotationImage Image, string Name, string Split)>();

        foreach (var image in project.Images)
        {
            var split = image.SplitText;
            var targetName = MakeUniqueName(image, used);
            if (!CopyImage(image, Path.Combine(outputRoot, "images", split, targetName), copyImages, result))
            {
                result.Warnings.Add($"图像不存在，已跳过：{image.Path}");
                continue;
            }

            exported.Add((image, targetName, split));
        }

        foreach (var split in new[] { "train", "valid", "test" })
        {
            var splitImages = exported.Where(item => item.Split == split).ToList();
            var document = BuildCocoDocument(project, splitImages, names, out var objectCount, out var imageCount);
            File.WriteAllText(Path.Combine(annotationsDirectory, $"instances_{split}.json"),
                JsonSerializer.Serialize(document, JsonOptions), new UTF8Encoding(false));

            if (split == "train") { result.Split = splits; }
            result.Images += imageCount;
            result.Objects += objectCount;
        }

        result.Split = splits;
        return result;
    }

    public static AnnotationExportResult ExportCvat(AnnotationProject project, string xmlPath)
    {
        var result = new AnnotationExportResult { Format = "CVAT", OutputPath = xmlPath };
        var names = BuildClassNames(project);

        var labels = names
            .Select(name => new XElement("label",
                new XElement("name", name),
                new XElement("attributes")))
            .ToArray();

        var root = new XElement("annotations",
            new XElement("version", "1.1"),
            new XElement("meta",
                new XElement("task",
                    new XElement("name", project.Name),
                    new XElement("labels", labels))));

        var imageId = 1;
        foreach (var image in project.Images)
        {
            var imageElement = new XElement("image",
                new XAttribute("id", imageId++),
                new XAttribute("name", image.DisplayName),
                new XAttribute("width", image.Width),
                new XAttribute("height", image.Height));

            foreach (var obj in image.Objects)
            {
                var polygon = CleanPolygon(obj.Polygon);
                if (polygon.Count < 3) continue;

                var points = string.Join(";", polygon.Select(point =>
                    $"{point.X.ToString("0.##", CultureInfo.InvariantCulture)},{point.Y.ToString("0.##", CultureInfo.InvariantCulture)}"));

                imageElement.Add(new XElement("polygon",
                    new XAttribute("label", ClassNameOf(obj, names)),
                    new XAttribute("points", points),
                    new XAttribute("z_order", 0),
                    new XAttribute("occluded", 0)));
                result.Objects++;
            }

            root.Add(imageElement);
            result.Images++;
        }

        var directory = Path.GetDirectoryName(xmlPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        new XDocument(root).Save(xmlPath);
        return result;
    }

    private static Dictionary<string, object?> BuildCocoDocument(
        AnnotationProject project,
        IReadOnlyList<(AnnotationImage Image, string Name, string Split)> images,
        IReadOnlyList<string> names,
        out int objectCount,
        out int imageCount)
    {
        objectCount = 0;
        imageCount = images.Count;

        var categories = names.Select((name, index) => new Dictionary<string, object?>
        {
            ["id"] = index + 1,
            ["name"] = string.IsNullOrWhiteSpace(name) ? $"class_{index}" : name,
            ["supercategory"] = "object"
        }).ToList();

        var cocoImages = new List<Dictionary<string, object?>>();
        var cocoAnnotations = new List<Dictionary<string, object?>>();
        var annotationId = 1;

        for (var i = 0; i < images.Count; i++)
        {
            var (image, name, _) = images[i];
            var imageId = i + 1;

            cocoImages.Add(new Dictionary<string, object?>
            {
                ["id"] = imageId,
                ["file_name"] = name,
                ["width"] = image.Width,
                ["height"] = image.Height,
                ["license"] = 1,
                ["date_captured"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["coco_url"] = string.Empty,
                ["flickr_url"] = string.Empty
            });

            foreach (var obj in image.Objects)
            {
                var polygon = CleanPolygon(obj.Polygon);
                if (polygon.Count < 3) continue;

                var area = MaskGeometry.PolygonArea(polygon);
                var bounds = MaskGeometry.PolygonBounds(polygon);
                if (area <= 0.5 || bounds.Width <= 0 || bounds.Height <= 0) continue;

                var flat = new List<double>(polygon.Count * 2);
                foreach (var point in polygon)
                {
                    flat.Add(Math.Round(point.X, 2));
                    flat.Add(Math.Round(point.Y, 2));
                }

                var categoryId = Math.Clamp(obj.ClassId, 0, Math.Max(0, categories.Count - 1)) + 1;

                cocoAnnotations.Add(new Dictionary<string, object?>
                {
                    ["id"] = annotationId++,
                    ["image_id"] = imageId,
                    ["category_id"] = categoryId,
                    ["segmentation"] = new List<List<double>> { flat },
                    ["area"] = Math.Round(area, 2),
                    ["bbox"] = new List<double>
                    {
                        Math.Round(bounds.X, 2),
                        Math.Round(bounds.Y, 2),
                        Math.Round(bounds.Width, 2),
                        Math.Round(bounds.Height, 2)
                    },
                    ["iscrowd"] = 0
                });
                objectCount++;
            }
        }

        var now = DateTime.UtcNow;
        return new Dictionary<string, object?>
        {
            ["info"] = new Dictionary<string, object?>
            {
                ["description"] = project.Name,
                ["url"] = string.Empty,
                ["version"] = "1.0",
                ["year"] = now.Year,
                ["contributor"] = "VisionFlow",
                ["date_created"] = now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            },
            ["licenses"] = new List<Dictionary<string, object?>>
            {
                new()
                {
                    ["id"] = 1,
                    ["name"] = "Unknown",
                    ["url"] = string.Empty
                }
            },
            ["categories"] = categories,
            ["images"] = cocoImages,
            ["annotations"] = cocoAnnotations
        };
    }

    private static string BuildDataYaml(string outputRoot, IReadOnlyList<string> names)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"path: {outputRoot.Replace('\\', '/')}");
        builder.AppendLine("train: images/train");
        builder.AppendLine("val: images/valid");
        builder.AppendLine("test: images/test");
        builder.AppendLine("names:");
        for (var i = 0; i < names.Count; i++)
        {
            builder.AppendLine($"  {i}: '{names[i].Replace("'", "''")}'");
        }

        return builder.ToString();
    }

    private static string ClassNameOf(AnnotationObject obj, IReadOnlyList<string> names)
    {
        if (!string.IsNullOrWhiteSpace(obj.ClassName)) return obj.ClassName;
        return obj.ClassId >= 0 && obj.ClassId < names.Count && !string.IsNullOrWhiteSpace(names[obj.ClassId])
            ? names[obj.ClassId]
            : $"class_{obj.ClassId}";
    }

    private static List<string> BuildClassNames(AnnotationProject project)
    {
        var maxClassId = project.Images
            .SelectMany(image => image.Objects)
            .Select(obj => obj.ClassId)
            .DefaultIfEmpty(-1)
            .Max();

        var count = Math.Max(Math.Max(project.ClassNames.Count, maxClassId + 1), 1);
        var names = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var name = i < project.ClassNames.Count ? project.ClassNames[i] : string.Empty;
            names.Add(string.IsNullOrWhiteSpace(name) ? $"class_{i}" : name);
        }

        return names;
    }

    private static string MakeUniqueName(AnnotationImage image, HashSet<string> used)
    {
        var name = image.DisplayName;
        if (string.IsNullOrWhiteSpace(name)) name = $"{image.Id}.jpg";

        if (used.Add(name)) return name;

        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var index = 1;
        string candidate;
        do
        {
            candidate = $"{stem}_{index++}{extension}";
        } while (!used.Add(candidate));

        return candidate;
    }

    private static bool CopyImage(AnnotationImage image, string targetPath, bool copy, AnnotationExportResult result)
    {
        try
        {
            if (!File.Exists(image.Path)) return false;

            var directory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);

            if (copy) File.Copy(image.Path, targetPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"复制失败：{image.Path}（{ex.Message}）");
            return false;
        }
    }

    /// <summary>清掉连续重复点，保证多边形有效。</summary>
    private static List<AnnotationPoint> CleanPolygon(IReadOnlyList<AnnotationPoint> points)
    {
        var result = new List<AnnotationPoint>(points.Count);
        foreach (var point in points)
        {
            if (result.Count > 0)
            {
                var last = result[^1];
                if (Math.Abs(last.X - point.X) < 0.01 && Math.Abs(last.Y - point.Y) < 0.01) continue;
            }

            result.Add(point);
        }

        if (result.Count > 2)
        {
            var first = result[0];
            var last = result[^1];
            if (Math.Abs(first.X - last.X) < 0.01 && Math.Abs(first.Y - last.Y) < 0.01)
            {
                result.RemoveAt(result.Count - 1);
            }
        }

        return result;
    }
}
