using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>循环结束节点。循环体每轮执行到这里后，引擎决定是否进入下一轮。</summary>
[AlgorithmNode("logic.loopend")]
public sealed class LoopEndNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.loopend",
        DisplayName = "循环结束（旧版）",
        Category = "逻辑",
        Description = "旧版循环结束标记，仅为兼容已有流程保留；新建流程请使用“循环”节点并在子工作流中编辑。",
        Icon = "FlagCheckered",
        AccentColor = "#7E57C2",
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
            new("Iterations", "循环次数", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Integer("Iterations", "循环次数", 0, 0, 100_000, 1, null, "运行时由引擎维护")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var iterations = context.Parameters.GetInt("Iterations", 0);
        var image = Passthrough(context.GetInput("Image"));
        var data = Passthrough(context.GetInput("Data"));

        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = image,
                ["Data"] = data,
                ["Iterations"] = (double)iterations
            },
            image,
            new Dictionary<string, double>
            {
                ["Iterations"] = iterations
            }));
    }

    private static object? Passthrough(object? value)
        => value is Mat mat ? new OpenCvImagePayload(mat) : value;
}
