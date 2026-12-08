using System.Collections.Concurrent;
using System.Globalization;
using OpenCvSharp;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// PDF 检测报告：用 QuestPDF 生成可直接归档、打印的检测报告，
/// 包含标题、流程信息、判定结论、结果图与运行数据表。
/// </summary>
[AlgorithmNode("io.pdfReport")]
public sealed class PdfReportNode : AlgorithmNodeBase
{
    static PdfReportNode()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        // 中文报告依赖系统字体；缺失时不抛异常，退回已注册的默认字体。
        QuestPDF.Settings.UseSystemFonts = true;
        QuestPDF.Settings.ThrowOnMissingFontFamilies = false;
    }

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "io.pdfReport",
        DisplayName = "PDF 报告",
        Category = "IO",
        Description = "用 QuestPDF 生成 A4 检测报告（PDF），包含判定结论、结果图与运行数据表。",
        Icon = "FilePdfBox",
        AccentColor = "#E53935",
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
            ParameterDefinition.Text("Footer", "页脚文字", "VisionFlow 检测报告"),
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
            context.Parameters.GetString("FileName", "{workflow}_report_{timestamp}"), context);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = $"report_{DateTime.Now:yyyyMMdd_HHmmss_fff}";
        }

        if (!fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".pdf";
        }

        var path = Path.Combine(folder, fileName);
        var rows = BuildRows(context, GetSnapshots(context));
        var passed = ResolvePassed(context);
        var image = context.GetInput("Image") switch
        {
            OpenCvImagePayload payload => payload.Mat,
            Mat mat => mat,
            _ => null
        };

        byte[] png = Array.Empty<byte>();
        if (image is not null && !image.Empty() && context.Parameters.GetBool("IncludeImage", true))
        {
            Cv2.ImEncode(".png", image, out var encoded);
            png = encoded ?? Array.Empty<byte>();
        }

        var includeData = context.Parameters.GetBool("IncludeData", true);
        var footer = context.Parameters.GetString("Footer", "VisionFlow 检测报告");
        var workflow = GetSharedString(context, RunSharedKeys.WorkflowName);
        var runId = context.RunId;
        var nodeName = context.Node.Name;

        try
        {
            var document = Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(28);
                    page.DefaultTextStyle(style => style.FontSize(10).FontFamily("Microsoft YaHei"));

                    page.Header().Column(column =>
                    {
                        column.Item().Text(title).FontSize(20).Bold().FontColor("#1A237E");
                        column.Item().PaddingTop(4).Text(text =>
                        {
                            text.Span("流程：").SemiBold();
                            text.Span(string.IsNullOrWhiteSpace(workflow) ? "-" : workflow);
                            text.Span("    运行 ID：").SemiBold();
                            text.Span(runId);
                        });
                        column.Item().Text(text =>
                        {
                            text.Span("节点：").SemiBold();
                            text.Span(nodeName);
                            text.Span("    生成时间：").SemiBold();
                            text.Span(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                        });
                        column.Item().PaddingTop(8).LineHorizontal(1).LineColor(Colors.Grey.Lighten1);
                    });

                    page.Content().PaddingVertical(12).Column(column =>
                    {
                        column.Spacing(12);

                        column.Item().Background(passed >= 0.5 ? "#E8F5E9" : "#FFEBEE").Padding(10).Text(text =>
                        {
                            text.Span("判定结论：").SemiBold();
                            text.Span(passed >= 0.5 ? "通过" : "未通过")
                                .Bold()
                                .FontColor(passed >= 0.5 ? "#2E7D32" : "#C62828");
                        });

                        if (png.Length > 0)
                        {
                            column.Item().Text("结果图").FontSize(13).Bold().FontColor("#3949AB");
                            column.Item().Image(png).FitWidth();
                        }

                        if (includeData && rows.Count > 0)
                        {
                            column.Item().Text("运行数据").FontSize(13).Bold().FontColor("#3949AB");
                            column.Item().Table(table =>
                            {
                                table.ColumnsDefinition(columns =>
                                {
                                    columns.RelativeColumn(2);
                                    columns.RelativeColumn(3);
                                });

                                table.Header(header =>
                                {
                                    header.Cell().Background("#F1F3FA").Padding(6).Text("项目").SemiBold();
                                    header.Cell().Background("#F1F3FA").Padding(6).Text("值").SemiBold();
                                });

                                foreach (var (key, value) in rows)
                                {
                                    table.Cell().BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(6).Text(key);
                                    table.Cell().BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(6).Text(value);
                                }
                            });
                        }
                    });

                    page.Footer().AlignCenter().Text(text =>
                    {
                        text.DefaultTextStyle(style => style.FontSize(8).FontColor(Colors.Grey.Darken1));
                        text.Span($"{footer}    第 ");
                        text.CurrentPageNumber();
                        text.Span(" / ");
                        text.TotalPages();
                        text.Span(" 页");
                    });
                });
            });

            var content = document.GeneratePdf();
            File.WriteAllBytes(path, content);
            var length = content.Length;
            context.Report(1);

            return Task.FromResult(NodeResult.Ok(
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Path"] = path,
                    ["Bytes"] = (double)length,
                    ["Passed"] = passed,
                    ["Success"] = "true"
                },
                null,
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Bytes"] = length,
                    ["Rows"] = rows.Count,
                    ["Passed"] = passed,
                    ["Success"] = 1
                }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"生成 PDF 报告失败：{ex.Message}", path));
        }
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
        var builder = new System.Text.StringBuilder(text.Length);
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
}
