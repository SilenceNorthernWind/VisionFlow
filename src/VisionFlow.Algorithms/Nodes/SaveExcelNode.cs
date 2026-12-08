using System.Collections.Concurrent;
using System.Globalization;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Office;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 存 Excel 模块：记录运行时间点、运行 ID、流程名称，并按“节点名.端口”绑定前面模块的运行数据，
/// 同时写入最终结果。默认追加写入，便于持续积累生产记录。
/// </summary>
[AlgorithmNode("io.saveExcel")]
public sealed class SaveExcelNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "io.saveExcel",
        DisplayName = "保存 Excel",
        Category = "IO",
        Description = "把运行时间、运行 ID、流程名、前面模块的输出与最终结果追加写入 .xlsx。",
        Icon = "FileExcelOutline",
        AccentColor = "#43A047",
        Inputs = new List<PortDefinition>
        {
            new("Value", "数据", "Any", true),
            new("Text", "文本", "Text", true),
            new("Result", "最终结果", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Path", "Excel 路径", "Text"),
            new("Rows", "写入行数", "Number"),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Folder("Folder", "保存目录", "留空则保存到系统临时目录下的 VisionFlow/output。"),
            ParameterDefinition.Text("FileName", "文件名", "运行记录.xlsx"),
            ParameterDefinition.Text("SheetName", "工作表名称", "运行记录"),
            ParameterDefinition.Text("Columns", "绑定列", string.Empty,
                "可选，逗号分隔，例如：模板匹配.Score, 颜色识别.Color；留空则写入所有已完成模块的标量输出。"),
            ParameterDefinition.Boolean("Append", "追加写入", true,
                "追加到已有文件末尾；关闭则每次覆盖。"),
            ParameterDefinition.Boolean("IncludeFinalResult", "包含最终结果列", true)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var folder = context.Parameters.GetString("Folder");
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = Path.Combine(Path.GetTempPath(), "VisionFlow", "output");
        }

        var fileName = context.Parameters.GetString("FileName", "运行记录.xlsx");
        if (!fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".xlsx";
        }

        var sheetName = context.Parameters.GetString("SheetName", "运行记录");
        var append = context.Parameters.GetBool("Append", true);
        var includeFinalResult = context.Parameters.GetBool("IncludeFinalResult", true);

        var headers = new List<string> { "运行时间", "运行ID", "流程名称", "当前节点" };
        var values = new List<object?>
        {
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            context.RunId,
            GetSharedString(context, RunSharedKeys.WorkflowName),
            context.Node.Name
        };

        var snapshots = GetSnapshots(context);
        var columns = ParseColumns(context.Parameters.GetString("Columns"));

        if (columns.Count == 0)
        {
            foreach (var snapshot in snapshots.Values.OrderBy(s => s.NodeName, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var (port, value) in snapshot.Outputs.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (!IsScalar(value)) continue;
                    headers.Add($"{snapshot.NodeName}.{port}");
                    values.Add(ToCellValue(value));
                }
            }
        }
        else
        {
            foreach (var column in columns)
            {
                headers.Add(column);
                values.Add(ResolveColumn(column, snapshots));
            }
        }

        if (includeFinalResult)
        {
            headers.Add("最终结果");
            values.Add(ResolveFinalResult(context));
        }

        var path = Path.Combine(folder, fileName);
        int totalRows;

        try
        {
            totalRows = SimpleXlsxWriter.Write(path, sheetName, headers, new[] { (IReadOnlyList<object?>)values }, append);
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"写入 Excel 失败：{ex.Message}", path));
        }

        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Path"] = path,
                ["Rows"] = (double)totalRows,
                ["Success"] = "true"
            },
            null,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Columns"] = headers.Count,
                ["Rows"] = totalRows
            }));
    }

    private static string GetSharedString(NodeExecutionContext context, string key)
        => context.SharedState.TryGetValue(key, out var value) ? value?.ToString() ?? string.Empty : string.Empty;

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

    private static string ResolveFinalResult(NodeExecutionContext context)
    {
        foreach (var port in new[] { "Result", "Text", "Value" })
        {
            var value = context.GetInput(port);
            if (value is not null)
            {
                return FormatValue(value);
            }
        }

        return string.Empty;
    }

    private static object? ToCellValue(object? value)
        => value switch
        {
            null => null,
            string text => text,
            bool flag => flag,
            IImagePayload => "<image>",
            Mat => "<image>",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };

    private static string FormatValue(object? value)
        => ToCellValue(value)?.ToString() ?? string.Empty;

    private static bool IsScalar(object? value)
        => value is string or bool or byte or sbyte or short or ushort or int or uint or long or ulong
            or float or double or decimal;
}
