using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 循环节点。双击节点可进入内置子工作流，引擎会按“循环次数”重复执行整个子工作流，
/// 子工作流中的“循环输入/循环输出”节点负责接收与回传主流程的数据。
/// </summary>
[AlgorithmNode("logic.loop")]
public sealed class LoopNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.loop",
        DisplayName = "循环 / 子流程",
        Category = "逻辑",
        Description = "一个节点同时承担循环与子流程两种用法：模式选“循环”时按次数重复执行内置子工作流；选“子流程”时整体执行一次。双击节点进入子工作流编辑，内置的“循环输入/循环输出”负责数据进出。",
        Icon = "Repeat",
        AccentColor = "#AB47BC",
        SupportsSubWorkflow = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("Data", "数据", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Data", "数据", "Any"),
            new("Index", "当前轮次", "Number"),
            new("Total", "总轮次", "Number"),
            new("Iterations", "已完成轮次", "Number"),
            new("Status", "状态", "Text"),
            new("DurationMs", "耗时", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "执行模式", new[] { "循环", "子流程" }, "循环",
                "循环：按循环次数重复执行；子流程：内置子工作流整体执行一次。两者共用同一套循环输入/循环输出端口。"),
            ParameterDefinition.Integer("Count", "循环次数", 3, 1, 100_000, 1, "次", "子工作流重复执行的次数（子流程模式忽略）"),
            ParameterDefinition.Text("Remark", "备注", "", "说明这个循环或子流程负责的处理内容"),
            Hidden(ParameterDefinition.Integer("Index", "当前轮次", 0, 0, 100_000, 1, null, "运行时由引擎维护")),
            Hidden(ParameterDefinition.Integer("Total", "总轮次", 0, 0, 100_000, 1, null, "运行时由引擎维护")),
            Hidden(ParameterDefinition.Integer("Iterations", "已完成轮次", 0, 0, 100_000, 1, null, "运行时由引擎维护"))
        }
    };

    public const string SubflowMode = "子流程";

    public static bool IsSubflowMode(NodeDefinition node)
        => node.Parameters.TryGetValue("Mode", out var mode)
           && string.Equals(mode?.Trim(), SubflowMode, StringComparison.Ordinal);

    private static ParameterDefinition Hidden(ParameterDefinition parameter)
    {
        parameter.Hidden = true;
        return parameter;
    }

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var subflow = string.Equals(context.Parameters.GetString("Mode"), SubflowMode, StringComparison.Ordinal);
        var index = subflow ? 0 : context.Parameters.GetInt("Index", 0);
        var total = subflow ? 1 : context.Parameters.GetInt("Total", context.Parameters.GetInt("Count", 0));
        var iterations = subflow ? 1 : context.Parameters.GetInt("Iterations", total);
        var image = Passthrough(context.GetInput("Image"));
        var data = Passthrough(context.GetInput("Data"));

        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = image,
                ["Data"] = data,
                ["Index"] = (double)index,
                ["Total"] = (double)total,
                ["Iterations"] = (double)iterations,
                ["Status"] = subflow ? "子流程完成" : $"循环完成（{iterations}/{total}）",
                ["DurationMs"] = 0d
            },
            image,
            new Dictionary<string, double>
            {
                ["Index"] = index,
                ["Total"] = total,
                ["Iterations"] = iterations
            }));
    }

    private static object? Passthrough(object? value)
        => value is Mat mat ? new OpenCvImagePayload(mat) : value;
}