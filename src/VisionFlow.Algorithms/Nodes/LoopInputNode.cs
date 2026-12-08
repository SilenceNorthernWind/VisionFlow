using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 循环子工作流的入口。执行时由调度器把主流程循环节点上的输入（图像/数据）
/// 和当前轮次注入到该节点的输出，子工作流内的节点从这里取数据。
/// </summary>
[AlgorithmNode("logic.loopinput")]
public sealed class LoopInputNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.loopinput",
        DisplayName = "循环输入",
        Category = "逻辑",
        Description = "放在循环子工作流中，接收主流程传入循环节点的图像与数据，并输出当前轮次。",
        Icon = "LoginVariant",
        AccentColor = "#8E24AA",
        Inputs = new List<PortDefinition>(),
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Data", "数据", "Any"),
            new("Index", "当前轮次", "Number"),
            new("Total", "总轮次", "Number")
        },
        Parameters = new List<ParameterDefinition>()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = null,
                ["Data"] = null,
                ["Index"] = 0d,
                ["Total"] = 0d
            },
            null,
            new Dictionary<string, double>
            {
                ["Index"] = 0,
                ["Total"] = 0
            }));
    }
}