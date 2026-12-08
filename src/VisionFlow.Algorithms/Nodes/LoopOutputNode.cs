using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 循环子工作流的出口。把最后一轮处理的图像/数据回传给主流程的循环节点。
/// </summary>
[AlgorithmNode("logic.loopoutput")]
public sealed class LoopOutputNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.loopoutput",
        DisplayName = "循环输出",
        Category = "逻辑",
        Description = "放在循环子工作流末尾，把最后一轮的图像与数据回传给主流程的循环节点。",
        Icon = "LogoutVariant",
        AccentColor = "#6A1B9A",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("Data", "数据", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Data", "数据", "Any")
        },
        Parameters = new List<ParameterDefinition>()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var image = Passthrough(context.GetInput("Image"));
        var data = Passthrough(context.GetInput("Data"));

        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = image,
                ["Data"] = data
            },
            image));
    }

    private static object? Passthrough(object? value)
        => value is Mat mat ? new OpenCvImagePayload(mat) : value;
}