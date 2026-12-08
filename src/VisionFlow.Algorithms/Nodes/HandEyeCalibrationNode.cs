using System.Globalization;
using System.Text.Json;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 手眼标定：用多组“图像坐标 → 机器人坐标”对应点拟合二维相似变换，
/// 把上游定位结果换算到机器人/工位坐标系，输出位置与姿态角度及残差。
/// </summary>
[AlgorithmNode("vision.handeye")]
public sealed class HandEyeCalibrationNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.handeye",
        DisplayName = "手眼标定",
        Category = "标定",
        Description = "根据多组图像/机器人对应点拟合相似变换，把定位结果换算为机器人坐标系位姿。",
        Icon = "Robot",
        AccentColor = "#00838F",
        Inputs = new List<PortDefinition>
        {
            new("Pose", "定位位姿", "Any", true),
            new("Image", "图像", "Image", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("RobotX", "机器人 X", "Number"),
            new("RobotY", "机器人 Y", "Number"),
            new("RobotAngle", "机器人角度", "Number"),
            new("Pose", "机器人位姿", "Pose"),
            new("RMSE", "拟合残差", "Number"),
            new("Transform", "变换矩阵", "Text"),
            new("Image", "标注图", "Image"),
            new("Passed", "是否成功", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Multiline("Points", "对应点",
                "100,80,320.5,210.2\n220,140,440.8,270.4",
                "每行“图像X,图像Y,机器人X,机器人Y”，至少 2 组，建议 4 组以上。"),
            ParameterDefinition.Number("TestX", "测试点 X", 0, -1_000_000, 1_000_000, 0.1, "px",
                "未接入定位位姿时使用该点做换算验证。"),
            ParameterDefinition.Number("TestY", "测试点 Y", 0, -1_000_000, 1_000_000, 0.1, "px"),
            ParameterDefinition.Number("AngleOffset", "角度补偿", 0, -360, 360, 0.1, "°"),
            ParameterDefinition.Number("MaxRMSE", "最大残差", 5, 0, 1_000_000, 0.1, "mm")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var pairs = ParsePairs(context.Parameters.GetString("Points"));
        if (pairs.Count < 2)
        {
            return Task.FromResult(Fail("手眼标定至少需要 2 组对应点，建议 4 组以上并覆盖工作范围。"));
        }

        var transform = FitSimilarity(pairs, out var rmse);
        if (transform is null)
        {
            return Task.FromResult(Fail("对应点退化（重合或共线），无法拟合手眼变换。"));
        }

        var (inputX, inputY, inputAngle) = ResolveInputPoint(context);
        var robot = transform.Value.Apply(inputX, inputY);
        var robotAngle = inputAngle + transform.Value.AngleDegrees + context.Parameters.GetDouble("AngleOffset", 0);

        var maxRmse = Math.Max(0, context.Parameters.GetDouble("MaxRMSE", 5));
        var passed = rmse <= maxRmse ? 1d : 0d;

        var sourceImage = GetImage(context);
        var annotated = sourceImage is null ? null : EnsureBgr(sourceImage);

        if (annotated is not null)
        {
            OpenCvSharp.Cv2.PutText(annotated,
                $"Robot ({robot.X:0.##}, {robot.Y:0.##}) angle={robotAngle:0.##} rmse={rmse:0.###}",
                new OpenCvSharp.Point(8, Math.Max(16, annotated.Height - 12)),
                OpenCvSharp.HersheyFonts.HersheyPlain, 0.7, new OpenCvSharp.Scalar(120, 255, 180), 1,
                OpenCvSharp.LineTypes.AntiAlias);
        }

        var matrixText = JsonSerializer.Serialize(new
        {
            scale = transform.Value.Scale,
            rotation = transform.Value.AngleDegrees,
            tx = transform.Value.Tx,
            ty = transform.Value.Ty,
            rmse
        });

        var payload = annotated is null ? null : Wrap(annotated);
        context.Report(1);

        var outputs = new Dictionary<string, object?>
        {
            ["RobotX"] = robot.X,
            ["RobotY"] = robot.Y,
            ["RobotAngle"] = robotAngle,
            ["Pose"] = new PoseData(robot.X, robot.Y, robotAngle, 1),
            ["RMSE"] = rmse,
            ["Transform"] = matrixText,
            ["Image"] = payload,
            ["Passed"] = passed
        };

        var metrics = new Dictionary<string, double>
        {
            ["RobotX"] = robot.X,
            ["RobotY"] = robot.Y,
            ["RobotAngle"] = robotAngle,
            ["RMSE"] = rmse,
            ["Pairs"] = pairs.Count,
            ["Passed"] = passed
        };

        return Task.FromResult(NodeResult.Ok(outputs, payload, metrics));
    }

    private static (double X, double Y, double Angle) ResolveInputPoint(NodeExecutionContext context)
    {
        var input = context.GetInput("Pose");
        if (input is PoseData poseData)
        {
            return (poseData.X, poseData.Y, poseData.Angle);
        }

        if (input is PoseOffset pose)
        {
            var x = (pose.ReferenceX >= 0 ? pose.ReferenceX : 0) + pose.DeltaX;
            var y = (pose.ReferenceY >= 0 ? pose.ReferenceY : 0) + pose.DeltaY;
            return (x, y, pose.AngleDegrees);
        }

        if (input is string text && !string.IsNullOrWhiteSpace(text))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                var x = ReadNumber(root, "x") ?? ReadNumber(root, "X") ?? ReadNumber(root, "cx") ?? 0;
                var y = ReadNumber(root, "y") ?? ReadNumber(root, "Y") ?? ReadNumber(root, "cy") ?? 0;
                var angle = ReadNumber(root, "angle") ?? ReadNumber(root, "Angle") ?? 0;
                return (x, y, angle);
            }
            catch (JsonException)
            {
                // 非 JSON 文本按参数测试点处理。
            }
        }

        return (context.Parameters.GetDouble("TestX", 0), context.Parameters.GetDouble("TestY", 0), 0);
    }

    private static double? ReadNumber(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;

    private static List<(double X, double Y, double Rx, double Ry)> ParsePairs(string text)
    {
        var pairs = new List<(double, double, double, double)>();
        if (string.IsNullOrWhiteSpace(text)) return pairs;

        foreach (var line in text.Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;

            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var rx)
                && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var ry))
            {
                pairs.Add((x, y, rx, ry));
            }
        }

        return pairs;
    }

    private readonly record struct Similarity(double Scale, double AngleDegrees, double Tx, double Ty)
    {
        public (double X, double Y) Apply(double x, double y)
        {
            var radians = AngleDegrees * Math.PI / 180d;
            var cos = Math.Cos(radians) * Scale;
            var sin = Math.Sin(radians) * Scale;
            return (cos * x - sin * y + Tx, sin * x + cos * y + Ty);
        }
    }

    /// <summary>最小二乘拟合二维相似变换（Umeyama 的二维闭式解）。</summary>
    private static Similarity? FitSimilarity(List<(double X, double Y, double Rx, double Ry)> pairs, out double rmse)
    {
        rmse = 0;
        var count = pairs.Count;
        var mx = pairs.Average(p => p.X);
        var my = pairs.Average(p => p.Y);
        var mrx = pairs.Average(p => p.Rx);
        var mry = pairs.Average(p => p.Ry);

        var a = 0d;
        var b = 0d;
        var norm = 0d;
        foreach (var pair in pairs)
        {
            var px = pair.X - mx;
            var py = pair.Y - my;
            var qx = pair.Rx - mrx;
            var qy = pair.Ry - mry;

            a += px * qx + py * qy;
            b += px * qy - py * qx;
            norm += px * px + py * py;
        }

        if (norm < 1e-9)
        {
            return null;
        }

        var angle = Math.Atan2(b, a);
        var scale = Math.Sqrt(a * a + b * b) / norm;
        if (scale < 1e-9)
        {
            return null;
        }

        var cos = Math.Cos(angle) * scale;
        var sin = Math.Sin(angle) * scale;
        var tx = mrx - (cos * mx - sin * my);
        var ty = mry - (sin * mx + cos * my);

        var transform = new Similarity(scale, angle * 180 / Math.PI, tx, ty);
        var squared = 0d;
        foreach (var pair in pairs)
        {
            var (rx, ry) = transform.Apply(pair.X, pair.Y);
            squared += (rx - pair.Rx) * (rx - pair.Rx) + (ry - pair.Ry) * (ry - pair.Ry);
        }

        rmse = Math.Sqrt(squared / Math.Max(1, count));
        return transform;
    }
}