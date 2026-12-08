using System.Globalization;
using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 标定纠偏：加载多点标定矩阵，把当前点位（轮廓匹配中心或任意点位）与设定基准点
/// 一起映射到工位坐标，输出两者的偏差，用于引导机器手或运动轴对位。
/// </summary>
[AlgorithmNode("vision.calibrationcorrection")]
public sealed class CalibrationCorrectionNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.calibrationcorrection",
        DisplayName = "标定纠偏",
        Category = "标定",
        Description = "加载标定矩阵，计算当前点位与基准点在工位坐标下的偏差（DX/DY/角度），用于机器手或轴对位。",
        Icon = "CrosshairsGps",
        AccentColor = "#00897B",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("Point", "当前点位", "Any", true),
            new("Pose", "位姿", "Any", true),
            new("Matrix", "标定矩阵", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("MappedX", "工位 X", "Number"),
            new("MappedY", "工位 Y", "Number"),
            new("DX", "纠偏 X", "Number"),
            new("DY", "纠偏 Y", "Number"),
            new("Angle", "纠偏角度", "Number"),
            new("Pose", "纠偏位姿", "Pose"),
            new("Passed", "是否在公差内", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.File("MatrixPath", "标定矩阵文件", "由“多点标定”节点保存"),
            ParameterDefinition.Multiline("MatrixJson", "标定矩阵 JSON", "",
                "没有矩阵文件时可直接粘贴；上游“标定矩阵”端口优先。"),
            ParameterDefinition.Boolean("UseMatrix", "使用标定矩阵", true,
                "关闭后直接把点位当作工位坐标处理。"),
            ParameterDefinition.Number("ReferenceX", "基准点 X", 0, -1_000_000, 1_000_000, 0.001, "px",
                "示教时的图像坐标，通常是轮廓匹配学习的中心。"),
            ParameterDefinition.Number("ReferenceY", "基准点 Y", 0, -1_000_000, 1_000_000, 0.001, "px"),
            ParameterDefinition.Number("PointX", "当前点 X", 0, -1_000_000, 1_000_000, 0.001, "px",
                "未连接“当前点位”端口时使用。"),
            ParameterDefinition.Number("PointY", "当前点 Y", 0, -1_000_000, 1_000_000, 0.001, "px"),
            ParameterDefinition.Number("ReferenceAngle", "基准角度", 0, -360, 360, 0.01, "°"),
            ParameterDefinition.Number("Tolerance", "对位公差", 0.05, 0, 100_000, 0.001, "mm"),
            ParameterDefinition.Boolean("Draw", "绘制纠偏", true)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var useMatrix = context.Parameters.GetBool("UseMatrix", true);
        var matrix = useMatrix ? ResolveMatrix(context) : CalibrationMatrix.Identity;
        if (useMatrix && matrix is null)
        {
            return Task.FromResult(Fail("没有可用的标定矩阵，请先运行“多点标定”或配置矩阵文件/JSON。"));
        }

        matrix ??= CalibrationMatrix.Identity;

        var current = ResolvePoint(context);
        if (current is null)
        {
            return Task.FromResult(Fail("没有可用的当前点位，请连接“当前点位”端口或填写当前点 X/Y。"));
        }

        var referenceX = context.Parameters.GetDouble("ReferenceX", 0);
        var referenceY = context.Parameters.GetDouble("ReferenceY", 0);

        var mapped = matrix.Map(current.Value.X, current.Value.Y);
        var mappedReference = matrix.Map(referenceX, referenceY);

        var dx = mapped.X - mappedReference.X;
        var dy = mapped.Y - mappedReference.Y;

        var pose = ReadPose(context.GetInput("Pose"));
        var referenceAngle = context.Parameters.GetDouble("ReferenceAngle", 0);
        var angle = NormalizeAngle((pose?.AngleDegrees ?? 0) - referenceAngle);

        var tolerance = Math.Max(0, context.Parameters.GetDouble("Tolerance", 0.05));
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var passed = distance <= tolerance ? 1d : 0d;

        var correction = new PoseOffset
        {
            DeltaX = dx,
            DeltaY = dy,
            AngleDegrees = angle,
            Scale = 1,
            ReferenceX = mappedReference.X,
            ReferenceY = mappedReference.Y
        };

        var image = context.GetInput("Image") switch
        {
            Mat mat => new OpenCvImagePayload(mat),
            _ => context.GetInput("Image")
        };

        if (context.Parameters.GetBool("Draw", true) && image is OpenCvImagePayload payload)
        {
            DrawResult(payload.Mat, current.Value, new Point2d(referenceX, referenceY), passed > 0);
        }

        context.Report(1);

        var unit = matrix.Unit;
        var metrics = new Dictionary<string, double>
        {
            ["MappedX"] = mapped.X,
            ["MappedY"] = mapped.Y,
            ["ReferenceMappedX"] = mappedReference.X,
            ["ReferenceMappedY"] = mappedReference.Y,
            ["DX"] = dx,
            ["DY"] = dy,
            ["Angle"] = angle,
            ["Distance"] = distance,
            ["Passed"] = passed
        };

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = image,
                ["MappedX"] = mapped.X,
                ["MappedY"] = mapped.Y,
                ["DX"] = dx,
                ["DY"] = dy,
                ["Angle"] = angle,
                ["Pose"] = new PoseData(correction.DeltaX, correction.DeltaY, correction.AngleDegrees, correction.Scale),
                ["PoseText"] = correction.ToJson(),
                ["Passed"] = passed,
                ["Unit"] = unit
            },
            image,
            metrics));
    }

    private static CalibrationMatrix? ResolveMatrix(NodeExecutionContext context)
    {
        var input = context.GetInput("Matrix");
        if (input is CalibrationMatrix direct)
        {
            return direct;
        }

        if (input is string text && !string.IsNullOrWhiteSpace(text))
        {
            var parsed = CalibrationMatrix.FromJson(text);
            if (parsed is not null)
            {
                return parsed;
            }
        }

        var path = context.Parameters.GetString("MatrixPath").Trim();
        if (!string.IsNullOrWhiteSpace(path))
        {
            var loaded = CalibrationMatrix.Load(path);
            if (loaded is not null)
            {
                return loaded;
            }
        }

        var inline = CalibrationMatrix.FromJson(context.Parameters.GetString("MatrixJson"));
        if (inline is not null)
        {
            return inline;
        }

        return context.SharedState.TryGetValue(RunSharedKeys.CalibrationMatrix, out var shared)
               && shared is string sharedJson
            ? CalibrationMatrix.FromJson(sharedJson)
            : null;
    }

    private static (double X, double Y)? ResolvePoint(NodeExecutionContext context)
    {
        var input = context.GetInput("Point");
        var point = PointData.Parse(input);
        if (point is not null)
        {
            return (point.X, point.Y);
        }

        if (input is string text && !string.IsNullOrWhiteSpace(text))
        {
            var parsed = CalibrationMatrix.ParsePairs(text);
            if (parsed.Count > 0)
            {
                return (parsed[0].ImageX, parsed[0].ImageY);
            }
        }

        return (
            context.Parameters.GetDouble("PointX", 0),
            context.Parameters.GetDouble("PointY", 0));
    }

    private static PoseOffset? ReadPose(object? value)
    {
        return value switch
        {
            PoseOffset pose => pose,
            PoseData poseData => new PoseOffset
            {
                DeltaX = poseData.X,
                DeltaY = poseData.Y,
                AngleDegrees = poseData.Angle,
                Scale = poseData.Scale
            },
            string text when !string.IsNullOrWhiteSpace(text) => PoseOffset.FromJson(text),
            IDictionary<string, object?> dictionary => PoseOffset.FromJson(JsonSerializer.Serialize(dictionary)),
            _ => null
        };
    }

    private static double NormalizeAngle(double angle)
    {
        while (angle > 180) angle -= 360;
        while (angle < -180) angle += 360;
        return angle;
    }

    private static void DrawResult(Mat image, (double X, double Y) current, Point2d reference, bool passed)
    {
        if (image.Empty())
        {
            return;
        }

        var color = passed ? new Scalar(80, 230, 120) : new Scalar(80, 80, 255);
        var currentPoint = new Point((int)Math.Round(current.X), (int)Math.Round(current.Y));
        var referencePoint = new Point((int)Math.Round(reference.X), (int)Math.Round(reference.Y));

        if (InImage(image, referencePoint))
        {
            Cv2.DrawMarker(image, referencePoint, new Scalar(0, 220, 255), MarkerTypes.Cross, 18, 1, LineTypes.AntiAlias);
            Cv2.PutText(image, "REF", new Point(referencePoint.X + 6, referencePoint.Y - 6),
                HersheyFonts.HersheyPlain, 0.5, new Scalar(0, 220, 255), 1, LineTypes.AntiAlias);
        }

        if (InImage(image, currentPoint))
        {
            Cv2.Circle(image, currentPoint, 5, color, 2, LineTypes.AntiAlias);
            Cv2.PutText(image, "CUR", new Point(currentPoint.X + 6, currentPoint.Y + 14),
                HersheyFonts.HersheyPlain, 0.5, color, 1, LineTypes.AntiAlias);
        }

        if (InImage(image, referencePoint) && InImage(image, currentPoint))
        {
            Cv2.Line(image, referencePoint, currentPoint, color, 1, LineTypes.AntiAlias);
        }
    }

    private static bool InImage(Mat image, Point point)
        => point.X >= 0 && point.Y >= 0 && point.X < image.Width && point.Y < image.Height;
}
