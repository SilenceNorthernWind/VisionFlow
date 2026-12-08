using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 位置修正：把上游定位结果（轮廓匹配/标定节点）转换为运行级位姿，
/// 写入共享状态后，后续节点的矩形 ROI 会自动跟随目标移动。
/// </summary>
[AlgorithmNode("vision.positioncorrection")]
public sealed class PositionCorrectionNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.positioncorrection",
        DisplayName = "位置修正",
        Category = "定位",
        Description = "接收定位节点的位姿，传递图像并写入运行级位置修正；后续节点的 ROI、卡尺与识别区域会跟随目标移动。",
        Icon = "AxisArrow",
        AccentColor = "#00897B",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("Pose", "位姿", "Any", true),
            new("X", "X 偏移", "Number", true),
            new("Y", "Y 偏移", "Number", true),
            new("Angle", "角度", "Number", true),
            new("Scale", "尺度", "Number", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Pose", "位姿", "Pose"),
            new("DX", "X 偏移", "Number"),
            new("DY", "Y 偏移", "Number"),
            new("Angle", "角度", "Number"),
            new("Scale", "尺度", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Boolean("Enabled", "启用位置修正", true),
            ParameterDefinition.Boolean("Reset", "重置为恒等位姿", false,
                "勾选后清除上游位姿，后续节点按原始位置处理。"),
            ParameterDefinition.Number("ExtraX", "附加 X 偏移", 0, -100_000, 100_000, 1, "px"),
            ParameterDefinition.Number("ExtraY", "附加 Y 偏移", 0, -100_000, 100_000, 1, "px"),
            ParameterDefinition.Number("ExtraAngle", "附加角度", 0, -360, 360, 0.1, "°")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var pose = context.Parameters.GetBool("Reset") || !context.Parameters.GetBool("Enabled", true)
            ? new PoseOffset()
            : BuildPose(context);

        pose = new PoseOffset
        {
            DeltaX = pose.DeltaX + context.Parameters.GetDouble("ExtraX", 0),
            DeltaY = pose.DeltaY + context.Parameters.GetDouble("ExtraY", 0),
            AngleDegrees = pose.AngleDegrees + context.Parameters.GetDouble("ExtraAngle", 0),
            Scale = Math.Abs(pose.Scale) < 1e-6 ? 1 : pose.Scale,
            ReferenceX = pose.ReferenceX,
            ReferenceY = pose.ReferenceY
        };

        context.SharedState[RunSharedKeys.PoseCorrection] = pose;
        context.Report(1);

        var image = context.GetInput("Image") switch
        {
            Mat mat => new OpenCvImagePayload(mat),
            _ => context.GetInput("Image")
        };

        var metrics = new Dictionary<string, double>
        {
            ["DX"] = pose.DeltaX,
            ["DY"] = pose.DeltaY,
            ["Angle"] = pose.AngleDegrees,
            ["Scale"] = pose.Scale,
            ["Configured"] = pose.IsIdentity ? 0 : 1
        };

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = image,
                ["Pose"] = new PoseData(pose.DeltaX, pose.DeltaY, pose.AngleDegrees, pose.Scale),
                ["PoseText"] = pose.ToJson(),
                ["DX"] = pose.DeltaX,
                ["DY"] = pose.DeltaY,
                ["Angle"] = pose.AngleDegrees,
                ["Scale"] = pose.Scale
            },
            image,
            metrics));
    }

    private static PoseOffset BuildPose(NodeExecutionContext context)
    {
        var raw = context.GetInput("Pose");
        switch (raw)
        {
            case PoseOffset pose:
                return pose;
            case PoseData poseData:
                return new PoseOffset
                {
                    DeltaX = poseData.X,
                    DeltaY = poseData.Y,
                    AngleDegrees = poseData.Angle,
                    Scale = poseData.Scale
                };
            case string text when !string.IsNullOrWhiteSpace(text):
                return PoseOffset.FromJson(text);
            case IDictionary<string, object?> dictionary:
                try
                {
                    return PoseOffset.FromJson(JsonSerializer.Serialize(dictionary));
                }
                catch
                {
                    break;
                }
        }

        var dx = ToDouble(context.GetInput("X"));
        var dy = ToDouble(context.GetInput("Y"));
        var angle = ToDouble(context.GetInput("Angle"));
        var scale = ToDouble(context.GetInput("Scale"), 1);

        return new PoseOffset
        {
            DeltaX = dx,
            DeltaY = dy,
            AngleDegrees = angle,
            Scale = Math.Abs(scale) < 1e-6 ? 1 : scale
        };
    }

    private static double ToDouble(object? value, double fallback = 0)
    {
        if (value is null)
        {
            return fallback;
        }

        return value switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            decimal m => (double)m,
            string text when double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => fallback
        };
    }
}