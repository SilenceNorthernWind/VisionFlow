using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 检测报告：把本次运行的结果图、模块输出与最终判定汇总成一个可直接查看的 HTML 文件。
/// 对应 VisionMaster 的检测记录/报告能力，默认输出到临时目录下的 VisionFlow/reports。
/// </summary>
[AlgorithmNode("io.report")]
public sealed class ReportNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "io.report",
        DisplayName = "检测报告",
        Category = "IO",
        Description = "把结果图、前面模块的标量输出与最终判定写成自包含 HTML 检测报告。",
        Icon = "FileChartOutline",
        AccentColor = "#26A69A",
        Inputs = new List<PortDefinition>
        {
            new("Image", "结果图", "Image", true),
            new("Data", "数据", "Any", true),
            new("Result", "最终结果", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Path", "报告路径", "Text"),
            new("Bytes", "文件大小", "Number"),
            new("Rows", "数据行数", "Number"),
            new("Passed", "判定", "Number"),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Folder("Folder", "保存目录", "留空则保存到系统临时目录下的 VisionFlow/reports。"),
            ParameterDefinition.Text("FileName", "文件名模板", "{workflow}_report_{timestamp}",
                "可用占位符：{workflow} 流程名、{node} 节点名、{run} 运行ID、{timestamp} 时间戳。"),
            ParameterDefinition.Text("Title", "报告标题", "检测报告"),
            ParameterDefinition.Text("Columns", "数据列", string.Empty,
                "可选，逗号分隔，例如：模板匹配.Score, 颜色识别.Color；留空则写入所有已完成模块的标量输出。"),
            ParameterDefinition.Boolean("IncludeImage", "包含结果图", true),
            ParameterDefinition.Boolean("IncludeData", "包含数据表", true)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var folder = context.Parameters.GetString("Folder");
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = Path.Combine(Path.GetTempPath(), "VisionFlow", "reports");
        }

        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"无法创建报告目录：{ex.Message}", folder));
        }

        var title = context.Parameters.GetString("Title", "检测报告");
        var fileName = ExpandTemplate(
            context.Parameters.GetString("FileName", "{workflow}_report_{timestamp}"),
            context);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = $"report_{DateTime.Now:yyyyMMdd_HHmmss_fff}";
        }

        if (!fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".html";
        }

        var path = Path.Combine(folder, fileName);
        var snapshots = GetSnapshots(context);
        var rows = BuildRows(context, snapshots);
        var passed = ResolvePassed(context);
        var image = context.GetInput("Image") switch
        {
            OpenCvImagePayload payload => payload.Mat,
            Mat mat => mat,
            _ => null
        };

        var html = BuildHtml(context, title, rows, passed, image);
        try
        {
            File.WriteAllText(path, html, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"写入报告失败：{ex.Message}", path));
        }

        var bytes = new FileInfo(path).Length;
        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Path"] = path,
                ["Bytes"] = (double)bytes,
                ["Rows"] = (double)rows.Count,
                ["Passed"] = passed,
                ["Success"] = "true"
            },
            null,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bytes"] = bytes,
                ["Rows"] = rows.Count,
                ["Passed"] = passed,
                ["Success"] = 1
            }));
    }

    private static string BuildHtml(
        NodeExecutionContext context,
        string title,
        IReadOnlyList<(string Key, string Value)> rows,
        double passed,
        Mat? image)
    {
        var workflow = GetSharedString(context, RunSharedKeys.WorkflowName);
        var builder = new StringBuilder();
        builder.AppendLine("<!DOCTYPE html>");
        builder.AppendLine("<html lang=\"zh-CN\"><head><meta charset=\"utf-8\" />");
        builder.AppendLine($"<title>{Encode(title)}</title>");
        builder.AppendLine("<style>");
        builder.AppendLine("body{font-family:'Microsoft YaHei UI',Segoe UI,sans-serif;background:#f6f7fb;color:#223;margin:0;padding:28px;}");
        builder.AppendLine(".card{max-width:960px;margin:0 auto;background:#fff;border-radius:12px;box-shadow:0 6px 24px rgba(30,40,80,.10);padding:28px;}");
        builder.AppendLine("h1{font-size:22px;margin:0 0 16px;}h2{font-size:15px;margin:24px 0 10px;color:#3949ab;}");
        builder.AppendLine(".meta{color:#667;font-size:12px;line-height:1.9;}");
        builder.AppendLine("table{border-collapse:collapse;width:100%;font-size:13px;}");
        builder.AppendLine("th,td{border-bottom:1px solid #e6e9f2;padding:8px 10px;text-align:left;}th{background:#f1f3fa;color:#334;}");
        builder.AppendLine(".pass{color:#2e7d32;font-weight:600;}.fail{color:#c62828;font-weight:600;}");
        builder.AppendLine("img{max-width:100%;border-radius:8px;border:1px solid #e0e4ee;}");
        builder.AppendLine("</style></head><body><div class=\"card\">");
        builder.AppendLine($"<h1>{Encode(title)}</h1>");

        builder.AppendLine("<div class=\"meta\">");
        builder.AppendLine($"流程：{Encode(workflow)}<br />");
        builder.AppendLine($"运行 ID：{Encode(context.RunId)}<br />");
        builder.AppendLine($"节点：{Encode(context.Node.Name)}<br />");
        builder.AppendLine($"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}<br />");
        builder.AppendLine($"判定：<span class=\"{(passed >= 0.5 ? "pass" : "fail")}\">{(passed >= 0.5 ? "通过" : "未通过")}</span>");
        builder.AppendLine("</div>");

        if (image is not null && !image.Empty() && context.Parameters.GetBool("IncludeImage", true))
        {
            if (Cv2.ImEncode(".png", image, out var encoded) && encoded.Length > 0)
            {
                builder.AppendLine("<h2>结果图</h2>");
                builder.AppendLine($"<img src=\"data:image/png;base64,{Convert.ToBase64String(encoded)}\" />");
            }
        }

        if (context.Parameters.GetBool("IncludeData", true))
        {
            builder.AppendLine("<h2>运行数据</h2>");
            builder.AppendLine("<table><thead><tr><th>项目</th><th>值</th></tr></thead><tbody>");
            foreach (var (key, value) in rows)
            {
                builder.AppendLine($"<tr><td>{Encode(key)}</td><td>{Encode(value)}</td></tr>");
            }

            builder.AppendLine("</tbody></table>");
        }

        builder.AppendLine("</div></body></html>");
        return builder.ToString();
    }

    private static List<(string Key, string Value)> BuildRows(
        NodeExecutionContext context,
        Dictionary<string, NodeOutputSnapshot> snapshots)
    {
        var rows = new List<(string, string)>();
        var columns = ParseColumns(context.Parameters.GetString("Columns"));

        if (columns.Count == 0)
        {
            foreach (var snapshot in snapshots.Values.OrderBy(s => s.NodeName, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var (port, value) in snapshot.Outputs.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (IsScalar(value))
                    {
                        rows.Add(($"{snapshot.NodeName}.{port}", FormatValue(value)));
                    }
                }
            }
        }
        else
        {
            foreach (var column in columns)
            {
                rows.Add((column, ResolveColumn(column, snapshots)));
            }
        }

        var data = context.GetInput("Data");
        if (data is not null && !IsScalar(data))
        {
            rows.Add(("数据输入", FormatValue(data)));
        }

        return rows;
    }

    private static double ResolvePassed(NodeExecutionContext context)
    {
        var value = context.GetInput("Result") ?? context.GetInput("Passed");
        return value switch
        {
            double number => number >= 0.5 ? 1 : 0,
            float number => number >= 0.5 ? 1 : 0,
            int number => number != 0 ? 1 : 0,
            long number => number != 0 ? 1 : 0,
            bool flag => flag ? 1 : 0,
            string text when bool.TryParse(text, out var flag) => flag ? 1 : 0,
            string text when text.Equals("OK", StringComparison.OrdinalIgnoreCase)
                            || text.Equals("通过", StringComparison.Ordinal)
                            || text.Equals("true", StringComparison.OrdinalIgnoreCase) => 1,
            _ => 0
        };
    }

    private static Dictionary<string, NodeOutputSnapshot> GetSnapshots(NodeExecutionContext context)
    {
        if (context.SharedState.TryGetValue(RunSharedKeys.NodeOutputs, out var value))
        {
            if (value is ConcurrentDictionary<string, NodeOutputSnapshot> concurrent)
            {
                return new Dictionary<string, NodeOutputSnapshot>(concurrent, StringComparer.Ordinal);
            }

            if (value is IDictionary<string, NodeOutputSnapshot> dictionary)
            {
                return new Dictionary<string, NodeOutputSnapshot>(dictionary, StringComparer.Ordinal);
            }
        }

        return new Dictionary<string, NodeOutputSnapshot>(StringComparer.Ordinal);
    }

    private static List<string> ParseColumns(string text)
        => string.IsNullOrWhiteSpace(text)
            ? new List<string>()
            : text.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();

    private static string ResolveColumn(string column, Dictionary<string, NodeOutputSnapshot> snapshots)
    {
        var separator = column.LastIndexOf('.');
        if (separator <= 0 || separator >= column.Length - 1)
        {
            return string.Empty;
        }

        var nodeName = column[..separator].Trim();
        var port = column[(separator + 1)..].Trim();
        var snapshot = snapshots.Values.FirstOrDefault(s =>
                           string.Equals(s.NodeName, nodeName, StringComparison.OrdinalIgnoreCase))
                       ?? snapshots.Values.FirstOrDefault(s =>
                           string.Equals(s.NodeId, nodeName, StringComparison.OrdinalIgnoreCase));

        if (snapshot is null)
        {
            return string.Empty;
        }

        if (port == "*")
        {
            return string.Join(", ",
                snapshot.Outputs
                    .Where(o => IsScalar(o.Value))
                    .Select(o => $"{o.Key}={FormatValue(o.Value)}"));
        }

        return snapshot.Outputs.TryGetValue(port, out var value) ? FormatValue(value) : string.Empty;
    }

    private static string ExpandTemplate(string template, NodeExecutionContext context)
    {
        var workflow = GetSharedString(context, RunSharedKeys.WorkflowName);
        var text = template
            .Replace("{workflow}", Sanitize(string.IsNullOrWhiteSpace(workflow) ? "workflow" : workflow), StringComparison.OrdinalIgnoreCase)
            .Replace("{node}", Sanitize(context.Node.Name), StringComparison.OrdinalIgnoreCase)
            .Replace("{run}", Sanitize(context.RunId), StringComparison.OrdinalIgnoreCase)
            .Replace("{timestamp}", DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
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

    private static string GetSharedString(NodeExecutionContext context, string key)
        => context.SharedState.TryGetValue(key, out var value) ? value?.ToString() ?? string.Empty : string.Empty;

    private static string FormatValue(object? value)
        => value switch
        {
            null => string.Empty,
            bool flag => flag ? "true" : "false",
            double number => number.ToString("0.####", CultureInfo.InvariantCulture),
            float number => number.ToString("0.####", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => value.ToString() ?? string.Empty
        };

    private static bool IsScalar(object? value)
        => value is string or bool or byte or sbyte or short or ushort or int or uint or long or ulong
            or float or double or decimal;

    private static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
}
