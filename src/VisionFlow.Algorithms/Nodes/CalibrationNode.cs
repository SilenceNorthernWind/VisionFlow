using System.Globalization;
using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 标定与位姿：根据图像坐标与工位坐标的对应点，解算平移/相似/仿射变换，
/// 输出相对基准的位姿并写入位置修正，供下游取放、对位等步骤使用。
/// 典型流程：标定 → 示教基准与目标 → 识别工位标记 → 解算并检查位姿 → 输出结果。
/// </summary>
[AlgorithmNode("vision.calibration")]
public sealed class CalibrationNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.calibration",
        DisplayName = "标定与位姿",
        Category = "标定",
        Description = "用图像点与工位点的对应关系解算平移/相似/仿射变换，输出位姿与残差，可写入位置修正供下游跟随。",
        Icon = "AxisArrow",
        AccentColor = "#3949AB",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("Points", "对应点", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Pose", "位姿", "Pose"),
            new("DX", "X 平移", "Number"),
            new("DY", "Y 平移", "Number"),
            new("Angle", "旋转角", "Number"),
            new("Scale", "尺度", "Number"),
            new("RMSE", "残差", "Number"),
            new("Passed", "是否满足精度", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "解算模式", new[] { "平移", "相似变换", "仿射" }, "相似变换"),
            ParameterDefinition.Multiline("Pairs", "对应点",
                "0,0,0,0\n100,0,100,0\n0,100,0,100",
                "每行：图像X,图像Y,工位X,工位Y。也可把上游识别的点 JSON 连接到 Points 端口。"),
            ParameterDefinition.Boolean("ApplyToDownstream", "写入位置修正", true,
                "勾选后后续节点的 ROI/卡尺会跟随该位姿移动。"),
            ParameterDefinition.Number("MaxRmse", "残差上限", 2, 0, 10_000, 0.1, "px"),
            ParameterDefinition.Text("Unit", "单位", "px")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var pairs = ParsePoints(context.GetInput("Points")) ?? ParsePairs(context.Parameters.GetString("Pairs"));
        if (pairs.Count == 0)
        {
            return Task.FromResult(Fail("没有可用的对应点，请填写“对应点”参数或连接 Points 输入"));
        }

        var mode = context.Parameters.GetString("Mode", "相似变换");
        var result = Solve(pairs, mode);
        if (result.Error is not null)
        {
            return Task.FromResult(Fail(result.Error));
        }

        var maxRmse = context.Parameters.GetDouble("MaxRmse", 2);
        var passed = result.Rmse <= maxRmse ? 1d : 0d;
        var pose = result.Pose!;

        if (context.Parameters.GetBool("ApplyToDownstream", true))
        {
            context.SharedState[RunSharedKeys.PoseCorrection] = pose;
        }

        var image = context.GetInput("Image") switch
        {
            Mat mat => new OpenCvImagePayload(mat),
            _ => context.GetInput("Image")
        };

        var details = JsonSerializer.Serialize(new
        {
            mode,
            pairs = pairs.Select(p => new { x = p.X, y = p.Y, stationX = p.StationX, stationY = p.StationY }),
            rmse = result.Rmse,
            pose = pose.ToJson()
        });

        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["DX"] = pose.DeltaX,
            ["DY"] = pose.DeltaY,
            ["Angle"] = pose.AngleDegrees,
            ["Scale"] = pose.Scale,
            ["RMSE"] = result.Rmse,
            ["Passed"] = passed,
            ["Pairs"] = pairs.Count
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
                ["Scale"] = pose.Scale,
                ["RMSE"] = result.Rmse,
                ["Passed"] = passed
            },
            image,
            metrics));
    }

    private static SolveResult Solve(IReadOnlyList<PointPair> pairs, string mode)
    {
        if (pairs.Count == 0)
        {
            return new SolveResult(null, 0, "没有对应点");
        }

        if (mode == "平移")
        {
            var dx = pairs.Average(p => p.StationX - p.X);
            var dy = pairs.Average(p => p.StationY - p.Y);
            var pose = new PoseOffset { DeltaX = dx, DeltaY = dy, AngleDegrees = 0, Scale = 1 };
            var rmse = Math.Sqrt(pairs.Average(p => Sqr(p.X + dx - p.StationX) + Sqr(p.Y + dy - p.StationY)));
            return new SolveResult(pose, rmse, null);
        }

        if (mode == "仿射")
        {
            if (pairs.Count < 3)
            {
                return new SolveResult(null, 0, "仿射解算至少需要 3 对对应点");
            }

            using var matrix = Cv2.GetAffineTransform(
                pairs.Take(3).Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray(),
                pairs.Take(3).Select(p => new Point2f((float)p.StationX, (float)p.StationY)).ToArray());

            var a = matrix.At<double>(0, 0);
            var b = matrix.At<double>(0, 1);
            var tx = matrix.At<double>(0, 2);
            var c = matrix.At<double>(1, 0);
            var d = matrix.At<double>(1, 1);
            var ty = matrix.At<double>(1, 2);

            var affineScale = Math.Sqrt(a * a + b * b);
            var angle = Math.Atan2(b, a) * 180 / Math.PI;
            var pose = new PoseOffset
            {
                DeltaX = tx,
                DeltaY = ty,
                AngleDegrees = angle,
                Scale = Math.Abs(affineScale) < 1e-6 ? 1 : affineScale,
                ReferenceX = 0,
                ReferenceY = 0
            };

            var rmse = Math.Sqrt(pairs.Average(p =>
            {
                var px = a * p.X + b * p.Y + tx;
                var py = c * p.X + d * p.Y + ty;
                return Sqr(px - p.StationX) + Sqr(py - p.StationY);
            }));

            return new SolveResult(pose, rmse, null);
        }

        // 相似变换：最小二乘估计旋转、尺度与平移。
        var sourceX = pairs.Average(p => p.X);
        var sourceY = pairs.Average(p => p.Y);
        var targetX = pairs.Average(p => p.StationX);
        var targetY = pairs.Average(p => p.StationY);

        var variance = pairs.Sum(p => Sqr(p.X - sourceX) + Sqr(p.Y - sourceY));
        if (variance < 1e-9)
        {
            return new SolveResult(null, 0, "对应点过于集中，无法解算旋转和尺度");
        }

        var dot = 0d;
        var cross = 0d;
        foreach (var p in pairs)
        {
            var sx = p.X - sourceX;
            var sy = p.Y - sourceY;
            var tx = p.StationX - targetX;
            var ty = p.StationY - targetY;
            dot += sx * tx + sy * ty;
            cross += sx * ty - sy * tx;
        }

        var angleRadians = Math.Atan2(cross, dot);
        var scale = Math.Sqrt(dot * dot + cross * cross) / variance;

        var poseSimilarity = new PoseOffset
        {
            DeltaX = targetX - sourceX,
            DeltaY = targetY - sourceY,
            AngleDegrees = angleRadians * 180 / Math.PI,
            Scale = Math.Abs(scale) < 1e-6 ? 1 : scale,
            ReferenceX = sourceX,
            ReferenceY = sourceY
        };

        var cos = Math.Cos(angleRadians) * poseSimilarity.Scale;
        var sin = Math.Sin(angleRadians) * poseSimilarity.Scale;
        var rmseSimilarity = Math.Sqrt(pairs.Average(p =>
        {
            var px = sourceX + (p.X - sourceX) * cos - (p.Y - sourceY) * sin + poseSimilarity.DeltaX;
            var py = sourceY + (p.X - sourceX) * sin + (p.Y - sourceY) * cos + poseSimilarity.DeltaY;
            return Sqr(px - p.StationX) + Sqr(py - p.StationY);
        }));

        return new SolveResult(poseSimilarity, rmseSimilarity, null);
    }

    private static List<PointPair>? ParsePoints(object? value)
    {
        if (value is null)
        {
            return null;
        }

        var text = value as string ?? TrySerialize(value);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var pairs = new List<PointPair>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.Array)
                {
                    var values = element.EnumerateArray()
                        .Where(v => v.ValueKind == JsonValueKind.Number)
                        .Select(v => v.GetDouble())
                        .ToArray();
                    if (values.Length >= 4)
                    {
                        pairs.Add(new PointPair(values[0], values[1], values[2], values[3]));
                    }
                }
                else if (element.ValueKind == JsonValueKind.Object)
                {
                    var x = Read(element, "x", "imageX", "X");
                    var y = Read(element, "y", "imageY", "Y");
                    var sx = Read(element, "stationX", "targetX", "X2", "u");
                    var sy = Read(element, "stationY", "targetY", "Y2", "v");
                    if (x.HasValue && y.HasValue && sx.HasValue && sy.HasValue)
                    {
                        pairs.Add(new PointPair(x.Value, y.Value, sx.Value, sy.Value));
                    }
                }
            }

            return pairs.Count > 0 ? pairs : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<PointPair> ParsePairs(string text)
    {
        var pairs = new List<PointPair>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return pairs;
        }

        foreach (var line in text.Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(new[] { ',', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
            {
                continue;
            }

            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var sx)
                && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var sy))
            {
                pairs.Add(new PointPair(x, y, sx, sy));
            }
        }

        return pairs;
    }

    private static string TrySerialize(object value)
    {
        try
        {
            return JsonSerializer.Serialize(value);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static double? Read(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var element))
            {
                continue;
            }

            if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var number))
            {
                return number;
            }

            if (element.ValueKind == JsonValueKind.String
                && double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        return null;
    }

    private static double Sqr(double value) => value * value;

    private sealed record PointPair(double X, double Y, double StationX, double StationY);

    private sealed record SolveResult(PoseOffset? Pose, double Rmse, string? Error);
}