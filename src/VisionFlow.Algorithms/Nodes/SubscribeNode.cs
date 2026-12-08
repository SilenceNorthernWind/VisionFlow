using System.Globalization;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 触发订阅：按“节点名.端口”或节点 Id 读取本次运行中其他节点已经产出的结果，
/// 无需连线即可把某个模块的输出复用到条件、通信或数据汇总环节。
/// </summary>
[AlgorithmNode("logic.subscribe")]
public sealed class SubscribeNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.subscribe",
        DisplayName = "触发订阅",
        Category = "逻辑",
        Description = "按“节点名.端口”订阅本次运行中其他节点的输出，例如 识别1.Text、测量1.Value；无需连线。",
        Icon = "DatabaseEyeOutline",
        AccentColor = "#26A69A",
        Inputs = new List<PortDefinition>
        {
            new("Trigger", "触发", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Value", "订阅值", "Any"),
            new("Text", "文本", "Text"),
            new("Found", "是否找到", "Number"),
            new("Message", "说明", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("Binding", "订阅目标", "识别1.Text", "节点名.端口，也支持节点 Id；留空时用下面的节点/端口"),
            ParameterDefinition.Text("SourceNode", "节点名或ID", "", "Binding 不含端口时使用"),
            ParameterDefinition.Text("Port", "端口", "Image", "读取该节点的哪个输出端口，* 表示第一个可用端口"),
            ParameterDefinition.Text("Default", "默认值", "", "未找到时输出")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var (source, port) = SplitBinding(context.Parameters.GetString("Binding", string.Empty));
        if (string.IsNullOrWhiteSpace(source))
        {
            source = context.Parameters.GetString("SourceNode", string.Empty);
            port = context.Parameters.GetString("Port", "Image");
        }

        if (string.IsNullOrWhiteSpace(port))
        {
            port = context.Parameters.GetString("Port", "Image");
        }

        var found = false;
        object? value = null;
        NodeOutputSnapshot? snapshot = null;

        if (!string.IsNullOrWhiteSpace(source)
            && context.SharedState.TryGetValue(RunSharedKeys.NodeOutputs, out var raw)
            && raw is System.Collections.IEnumerable entries)
        {
            foreach (var entry in entries)
            {
                if (entry is not System.Collections.Generic.KeyValuePair<string, NodeOutputSnapshot> pair)
                {
                    continue;
                }

                var candidate = pair.Value;
                if (string.Equals(candidate.NodeId, source, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candidate.NodeName, source, StringComparison.OrdinalIgnoreCase))
                {
                    snapshot = candidate;
                    break;
                }
            }
        }

        if (snapshot is not null)
        {
            if (string.IsNullOrWhiteSpace(port) || port == "*")
            {
                var first = snapshot.Outputs.FirstOrDefault();
                found = !string.IsNullOrWhiteSpace(first.Key);
                value = first.Value;
                if (found)
                {
                    port = first.Key;
                }
            }
            else
            {
                found = snapshot.Outputs.TryGetValue(port, out value);
            }
        }

        if (!found)
        {
            value = context.Parameters.GetString("Default", string.Empty);
            if (string.IsNullOrEmpty(Convert.ToString(value, CultureInfo.InvariantCulture)))
            {
                value = null;
            }
        }

        var text = ToText(value);
        var message = snapshot is null
            ? $"未找到节点“{source}”，可先用连线或完整运行产生中间结果"
            : found
                ? $"已订阅 {snapshot.NodeName}.{port} = {Describe(text)}"
                : $"节点“{snapshot.NodeName}”没有端口“{port}”，可用端口：{string.Join("、", snapshot.Outputs.Keys)}";

        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Value"] = value,
                ["Text"] = text,
                ["Found"] = found ? 1d : 0d,
                ["Message"] = message
            },
            value as IImagePayload,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Found"] = found ? 1 : 0
            }));
    }

    private static (string Source, string Port) SplitBinding(string binding)
    {
        var text = binding?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return (string.Empty, string.Empty);
        }

        var index = text.LastIndexOf('.');
        return index > 0 && index < text.Length - 1
            ? (text[..index].Trim(), text[(index + 1)..].Trim())
            : (text, string.Empty);
    }

    private static string ToText(object? value)
        => value switch
        {
            null => string.Empty,
            IImagePayload image => $"<image {image.Width}x{image.Height}>",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => value.ToString() ?? string.Empty
        };

    private static string Describe(string text)
        => string.IsNullOrWhiteSpace(text) ? "“”" : $"“{text}”";
}