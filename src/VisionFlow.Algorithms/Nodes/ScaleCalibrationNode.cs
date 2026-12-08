using System.Globalization;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 尺寸标定：用已知像素长度与实际长度求像素当量（mm/px），
/// 把上游测量值换算成物理单位，供尺寸、间隙与直径判定使用。
/// </summary>
[AlgorithmNode("vision.scale")]
public sealed class ScaleCalibrationNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.scale",
        DisplayName = "尺寸标定",
        Category = "标定",
        Description = "用已知像素长度与实际长度计算像素当量，把测量值从像素换算为毫米等物理单位。",
        Icon = "RulerSquareCompass",
        AccentColor = "#00838F",
        Inputs = new List<PortDefinition>
        {
            new("Value", "像素测量值", "Number", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Value", "物理测量值", "Number"),
            new("Scale", "像素当量", "Number"),
            new("PixelValue", "像素测量值", "Number"),
            new("Unit", "单位", "Text"),
            new("Passed", "是否有效", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Number("PixelLength", "已知像素长度", 100, 0.0001, 10_000_000, 1, "px"),
            ParameterDefinition.Number("RealLength", "实际长度", 10, 0.000001, 10_000_000, 0.01, "mm"),
            ParameterDefinition.Text("Unit", "单位", "mm"),
            ParameterDefinition.Number("InputValue", "像素测量值（未接线时）", 0, -1_000_000, 1_000_000, 0.001, "px"),
            ParameterDefinition.Number("MinValue", "换算下限", -1_000_000, -1_000_000, 1_000_000, 0.01),
            ParameterDefinition.Number("MaxValue", "换算上限", 1_000_000, -1_000_000, 1_000_000, 0.01)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var pixelLength = context.Parameters.GetDouble("PixelLength", 100);
        var realLength = context.Parameters.GetDouble("RealLength", 10);
        if (pixelLength <= 0 || realLength <= 0)
        {
            return Task.FromResult(Fail("已知像素长度与实际长度必须大于 0。"));
        }

        var scale = realLength / pixelLength;
        var pixelValue = ReadNumber(context.GetInput("Value"))
                         ?? context.Parameters.GetDouble("InputValue", 0);
        var converted = pixelValue * scale;

        var min = context.Parameters.GetDouble("MinValue", -1_000_000);
        var max = context.Parameters.GetDouble("MaxValue", 1_000_000);
        if (max < min) (min, max) = (max, min);
        var passed = converted >= min && converted <= max ? 1d : 0d;
        var unit = context.Parameters.GetString("Unit", "mm");

        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Scale"] = scale,
            ["PixelValue"] = pixelValue,
            ["Value"] = converted,
            ["Passed"] = passed
        };

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Value"] = converted,
                ["Scale"] = scale,
                ["PixelValue"] = pixelValue,
                ["Unit"] = unit,
                ["Passed"] = passed
            },
            null,
            metrics));
    }

    private static double? ReadNumber(object? value)
    {
        if (value is null) return null;
        if (value is double d) return d;
        if (value is float f) return f;
        if (value is int i) return i;
        if (value is long l) return l;
        return double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}