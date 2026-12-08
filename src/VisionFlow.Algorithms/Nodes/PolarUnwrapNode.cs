using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 圆环展开：以指定圆心把圆环/极坐标区域展开为矩形图像，
/// 便于对瓶盖、轴承、齿轮等旋转工件做直线化检测。
/// </summary>
[AlgorithmNode("image.polarunwrap")]
public sealed class PolarUnwrapNode : AlgorithmNodeBase
{
    private static readonly string[] Modes = { "圆环展开", "对数极坐标" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.polarunwrap",
        DisplayName = "圆环展开",
        Category = "图像处理",
        Description = "围绕圆心把圆环区域展开为矩形，支持线性与对数极坐标。",
        Icon = "CircleExpand",
        AccentColor = "#FFB300",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "展开图", "Image"),
            new("Width", "输出宽度", "Number"),
            new("Height", "输出高度", "Number"),
            new("CenterX", "圆心 X", "Number"),
            new("CenterY", "圆心 Y", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "展开方式", Modes, "圆环展开"),
            ParameterDefinition.Number("CenterX", "圆心 X", -1, -1, 100000, 1, "px", "-1 表示图像中心。"),
            ParameterDefinition.Number("CenterY", "圆心 Y", -1, -1, 100000, 1, "px", "-1 表示图像中心。"),
            ParameterDefinition.Number("Radius", "最大半径", 0, 0, 100000, 1, "px", "0 表示按图像短边自动计算。"),
            ParameterDefinition.Integer("OutputWidth", "输出宽度", 720, 16, 8192, 1, "px"),
            ParameterDefinition.Integer("OutputHeight", "输出高度", 360, 16, 8192, 1, "px")
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var bgr = EnsureBgr(roi.Image);

        var centerX = context.Parameters.GetDouble("CenterX", -1);
        var centerY = context.Parameters.GetDouble("CenterY", -1);
        if (centerX < 0)
        {
            centerX = bgr.Width / 2d;
        }

        if (centerY < 0)
        {
            centerY = bgr.Height / 2d;
        }

        var radius = context.Parameters.GetDouble("Radius", 0);
        if (radius <= 0)
        {
            radius = Math.Min(bgr.Width / 2d, bgr.Height / 2d);
        }

        var outputWidth = Math.Clamp(context.Parameters.GetInt("OutputWidth", 720), 16, 8192);
        var outputHeight = Math.Clamp(context.Parameters.GetInt("OutputHeight", 360), 16, 8192);
        var mode = context.Parameters.GetString("Mode", "圆环展开");

        using var output = new Mat();
        Cv2.WarpPolar(
            bgr,
            output,
            new Size(outputWidth, outputHeight),
            new Point2f((float)centerX, (float)centerY),
            radius,
            InterpolationFlags.Linear,
            string.Equals(mode, "对数极坐标", StringComparison.OrdinalIgnoreCase)
                ? WarpPolarMode.Log
                : WarpPolarMode.Linear);

        var payload = Wrap(output.Clone());
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Width"] = outputWidth,
            ["Height"] = outputHeight,
            ["CenterX"] = centerX,
            ["CenterY"] = centerY
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Width"] = (double)outputWidth,
                ["Height"] = (double)outputHeight,
                ["CenterX"] = centerX,
                ["CenterY"] = centerY
            },
            payload,
            metrics));
    }
}