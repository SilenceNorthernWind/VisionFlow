using System.Globalization;
using System.Text;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 存图模块：把结果图按指定格式（PNG/JPG/BMP/TIFF/WebP）与压缩质量保存到磁盘，
/// 支持文件名占位符，图像继续向下游透传。
/// </summary>
[AlgorithmNode("io.saveImage")]
public sealed class SaveImageNode : AlgorithmNodeBase
{
    private static readonly string[] Formats = { "PNG", "JPG", "BMP", "TIFF", "WebP" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "io.saveImage",
        DisplayName = "保存图像",
        Category = "IO",
        Description = "把最终结果图保存为指定格式并设置压缩质量，输出保存路径与文件大小。",
        Icon = "ContentSave",
        AccentColor = "#66BB6A",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Path", "保存路径", "Text"),
            new("FileSize", "文件大小", "Number"),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Folder("Folder", "保存目录", "留空则保存到系统临时目录下的 VisionFlow/output。"),
            ParameterDefinition.Text("FileName", "文件名模板", "{workflow}_{timestamp}",
                "可用占位符：{workflow} 流程名、{node} 节点名、{run} 运行ID、{timestamp} 时间戳。"),
            ParameterDefinition.Choice("Format", "图片格式", Formats, "PNG"),
            ParameterDefinition.Integer("Quality", "压缩质量", 90, 1, 100, 1, "%",
                "JPG/WebP 为质量，PNG 为压缩级别（数字越大压缩越强）。"),
            ParameterDefinition.Boolean("Overwrite", "同名覆盖", false)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var image = RequireImage(context);
        var format = context.Parameters.GetString("Format", "PNG").ToUpperInvariant();
        var quality = Math.Clamp(context.Parameters.GetInt("Quality", 90), 1, 100);
        var overwrite = context.Parameters.GetBool("Overwrite", false);

        var folder = context.Parameters.GetString("Folder");
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = Path.Combine(Path.GetTempPath(), "VisionFlow", "output");
        }

        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"无法创建保存目录：{ex.Message}", folder));
        }

        var extension = format switch
        {
            "JPG" => ".jpg",
            "BMP" => ".bmp",
            "TIFF" => ".tif",
            "WEBP" => ".webp",
            _ => ".png"
        };

        var fileName = ExpandTemplate(
            context.Parameters.GetString("FileName", "{workflow}_{timestamp}"),
            context,
            extension);

        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = $"image_{DateTime.Now:yyyyMMdd_HHmmss_fff}{extension}";
        }

        if (!fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            fileName += extension;
        }

        var path = Path.Combine(folder, fileName);
        if (!overwrite)
        {
            path = MakeUniquePath(path);
        }

        try
        {
            var parameters = BuildEncodingParams(format, quality);
            var saved = parameters.Length > 0
                ? Cv2.ImWrite(path, image, parameters)
                : Cv2.ImWrite(path, image);

            if (!saved || !File.Exists(path))
            {
                return Task.FromResult(NodeResult.Failure("图像写入失败，请检查目录权限与格式。", path));
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"保存图像失败：{ex.Message}", path));
        }

        var length = new FileInfo(path).Length;
        var payload = Wrap(image.Clone());
        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Path"] = path,
                ["FileSize"] = (double)length,
                ["Success"] = "true"
            },
            payload,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["FileSize"] = length,
                ["Width"] = image.Width,
                ["Height"] = image.Height
            }));
    }

    private static ImageEncodingParam[] BuildEncodingParams(string format, int quality)
    {
        return format switch
        {
            "JPG" => new[] { new ImageEncodingParam(ImwriteFlags.JpegQuality, quality) },
            "WEBP" => new[] { new ImageEncodingParam(ImwriteFlags.WebPQuality, quality) },
            "PNG" => new[]
            {
                // PNG 的“质量”映射到压缩级别：质量越高，压缩越轻（文件更大、速度更快）。
                new ImageEncodingParam(ImwriteFlags.PngCompression, Math.Clamp(9 - quality / 12, 0, 9))
            },
            _ => Array.Empty<ImageEncodingParam>()
        };
    }

    private static string ExpandTemplate(string template, NodeExecutionContext context, string extension)
    {
        var workflow = context.SharedState.TryGetValue(RunSharedKeys.WorkflowName, out var name)
            ? name?.ToString() ?? "workflow"
            : "workflow";

        var text = template
            .Replace("{workflow}", Sanitize(workflow), StringComparison.OrdinalIgnoreCase)
            .Replace("{node}", Sanitize(context.Node.Name), StringComparison.OrdinalIgnoreCase)
            .Replace("{run}", context.RunId, StringComparison.OrdinalIgnoreCase)
            .Replace("{timestamp}", DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{ext}", extension, StringComparison.OrdinalIgnoreCase);

        return text.Trim();
    }

    private static string Sanitize(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            builder.Append(invalid.Contains(c) || c == ' ' ? '_' : c);
        }

        return builder.Length == 0 ? "workflow" : builder.ToString();
    }

    private static string MakeUniquePath(string path)
    {
        if (!File.Exists(path)) return path;

        var directory = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var index = 1; index < 10_000; index++)
        {
            var candidate = Path.Combine(directory, $"{name}_{index}{extension}");
            if (!File.Exists(candidate)) return candidate;
        }

        return path;
    }
}
