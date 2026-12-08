using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 子流程 / 组合模块。双击节点进入内置子工作流编辑，
/// 子流程中的“循环输入/循环输出”节点负责接收与回传主流程的图像和数据。
/// </summary>
[AlgorithmNode("logic.subflow")]
public sealed class SubflowNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.subflow",
        DisplayName = "子流程",
        Category = "逻辑",
        Description = "把一个可复用的检测组合封装成子流程。双击节点进入编辑；子流程内的“循环输入/循环输出”模拟数据进出。",
        Icon = "ViewDashboardOutline",
        AccentColor = "#5C6BC0",
        SupportsSubWorkflow = true,
        // 已合并进“循环 / 子流程”节点（logic.loop，Mode=子流程）。
        // 保留该类型只为兼容旧流程，节点工具箱不再展示。
        Hidden = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("Data", "数据", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Data", "数据", "Any"),
            new("Status", "状态", "Text"),
            new("DurationMs", "耗时", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("Remark", "备注", "", "说明这个组合模块负责的检测内容")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        // 未配置子流程（或引擎未展开子流程）时按直通处理，保证流程仍可运行。
        var image = Passthrough(context.GetInput("Image"));
        var data = Passthrough(context.GetInput("Data"));

        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = image,
                ["Data"] = data,
                ["Status"] = "未配置子流程",
                ["DurationMs"] = 0d
            },
            image));
    }

    private static object? Passthrough(object? value)
        => value is Mat mat ? new OpenCvImagePayload(mat) : value;
}