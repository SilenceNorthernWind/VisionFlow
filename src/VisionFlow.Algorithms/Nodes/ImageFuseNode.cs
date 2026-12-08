using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 图像融合：把两路同尺寸图像按加权、相加、相乘、最大值或差值合并，
/// 可用于多光源合成、背景抑制与差异对比。
/// </summary>
[AlgorithmNode("image.fuse")]
public sealed class ImageFuseNode : AlgorithmNodeBase
{
    private static readonly string[] Modes = { "加权", "相加", "相乘", "最大值", "差值" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.fuse",
        DisplayName = "图像融合",
        Category = "图像处理",
        Description = "把 A/B 两路图像按加权、相加、相乘、最大值或绝对差融合为一张图像。",
        Icon = "Blend",
        AccentColor = "#FFB300",
        Inputs = new List<PortDefinition>
        {
            new("A", "图像 A", "Image"),
            new("B", "图像 B", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "融合图", "Image"),
            new("Mean", "融合均值", "Number"),
            new("Passed", "完成", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "融合方式", Modes, "加权"),
            ParameterDefinition.Number("Alpha", "A 权重", 0.5, 0, 1, 0.05)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var imageA = GetImage(context, "A") ?? GetImage(context, "Image");
        var imageB = GetImage(context, "B");
        if (imageA is null || imageB is null)
        {
            return Task.FromResult(Fail("图像融合需要 A、B 两路有效图像输入。"));
        }

        using var a = EnsureBgr(imageA);
        using var b = EnsureBgr(imageB);
        using var resizedB = new Mat();
        if (b.Size() != a.Size())
        {
            Cv2.Resize(b, resizedB, a.Size(), 0, 0, InterpolationFlags.Linear);
        }
        else
        {
            b.CopyTo(resizedB);
        }

        using var output = new Mat();
        var mode = context.Parameters.GetString("Mode", "加权");
        var alpha = Math.Clamp(context.Parameters.GetDouble("Alpha", 0.5), 0, 1);

        switch (mode)
        {
            case "相加":
                Cv2.Add(a, resizedB, output);
                break;
            case "相乘":
                Cv2.Multiply(a, resizedB, output, 1d / 255d);
                break;
            case "最大值":
                Cv2.Max(a, resizedB, output);
                break;
            case "差值":
                Cv2.Absdiff(a, resizedB, output);
                break;
            default:
                Cv2.AddWeighted(a, alpha, resizedB, 1 - alpha, 0, output);
                break;
        }

        using var gray = EnsureGray(output);
        var mean = Cv2.Mean(gray).Val0;

        var payload = Wrap(output.Clone());
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Mean"] = mean,
            ["Passed"] = 1
        };

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Mean"] = mean,
                ["Passed"] = 1d
            },
            payload,
            metrics));
    }
}