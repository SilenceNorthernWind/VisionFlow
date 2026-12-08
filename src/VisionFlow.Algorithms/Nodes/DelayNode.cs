using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>延时节点：等待指定毫秒数，可把输入图像原样传递到下游。</summary>
[AlgorithmNode("logic.delay")]
public sealed class DelayNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.delay",
        DisplayName = "延时",
        Category = "逻辑",
        Description = "等待指定时间后再继续，常用于节拍控制或等待外部设备就绪。",
        Icon = "TimerSand",
        AccentColor = "#8D6E63",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Done", "完成", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Integer("DelayMs", "延时", 500, 0, 600_000, 50, "ms", "为 0 时立即通过")
        }
    };

    public override async Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var delayMs = Math.Clamp(context.Parameters.GetInt("DelayMs", 500), 0, 600_000);
        var image = Passthrough(context.GetInput("Image"));

        context.Report(0.2, $"等待 {delayMs} ms");

        if (delayMs > 0)
        {
            await Task.Delay(delayMs, context.CancellationToken).ConfigureAwait(false);
        }

        context.Report(1);

        return NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = image,
                ["Done"] = "true"
            },
            image,
            new Dictionary<string, double>
            {
                ["DelayMs"] = delayMs
            });
    }

    private static object? Passthrough(object? value)
        => value is Mat mat ? new OpenCvImagePayload(mat) : value;
}
