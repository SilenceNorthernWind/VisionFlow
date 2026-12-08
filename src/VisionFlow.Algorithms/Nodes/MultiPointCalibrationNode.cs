using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 多点标定：九点（9 组平面点）或十二点（9 组平面点 + 3 组旋转姿态点）最小二乘求解
/// 图像 → 工位的 3×3 仿射矩阵，输出矩阵 JSON 并可保存为标定文件。
/// 参数统一在双击弹出的标定窗口中编辑；勾选“绘制标定点（自动采集）”后，
/// 每运行一次节点就从上游结构化结果采集一组图像中心点与角度，累计到 9/12 组后解算。
/// </summary>
[AlgorithmNode("vision.multipointcalibration")]
public sealed class MultiPointCalibrationNode : AlgorithmNodeBase
{
    public const string ModeKey = "Mode";
    public const string AutoCaptureKey = "Draw";
    public const string AutoSourceKey = "AutoSource";
    public const string PairsKey = "Pairs";
    public const string TargetsKey = "Targets";
    public const string SamplesKey = "Samples";
    public const string SaveMatrixKey = "SaveMatrix";
    public const string MatrixPathKey = "MatrixPath";
    public const string UnitKey = "Unit";
    public const string MaxRmseKey = "MaxRmse";

    public const string TwelvePointMode = "十二点";

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.multipointcalibration",
        DisplayName = "多点标定",
        Category = "标定",
        Description = "九点或十二点标定：双击节点进入标定界面，手工填写工位点，或勾选自动采集，每次运行从上游轮廓匹配/ROI 的中心点与角度取一组图像点，累计到 9/12 组后求 3×3 标定矩阵。",
        Icon = "Grid",
        AccentColor = "#5E35B1",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("Points", "标定点 / 结构化结果", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Matrix", "标定矩阵", "Text"),
            new("Angle", "矩阵旋转角", "Number"),
            new("Scale", "矩阵尺度", "Number"),
            new("RMSE", "残差", "Number"),
            new("PointCount", "使用点数", "Number"),
            new("Passed", "是否合格", "Number"),
            new("Status", "状态", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            Hidden(ParameterDefinition.Choice(ModeKey, "标定模式", new[] { "九点", "十二点" }, "九点",
                "九点用 9 组平面对应点；十二点额外使用 3 组带旋转角的姿态点，提高旋转精度。")),
            Hidden(ParameterDefinition.Boolean(AutoCaptureKey, "绘制标定点（自动采集）", false,
                "勾选后每次运行自动从上游结果采集一组图像点；不勾选则使用手工填写的标定点。")),
            Hidden(ParameterDefinition.Choice(AutoSourceKey, "采集来源", new[] { "自动", "轮廓匹配", "ROI 中心" }, "自动",
                "自动：优先使用上游结构化结果的中心点；轮廓匹配：只接受匹配类节点结果；ROI 中心：使用上游 ROI 的中心。")),
            Hidden(ParameterDefinition.Multiline(PairsKey, "手工标定点", DefaultPairsText,
                "每行：图像X,图像Y,工位X,工位Y[,设备角度]。十二点模式需要 12 行。")),
            Hidden(ParameterDefinition.Multiline(TargetsKey, "工位点", DefaultTargetsText,
                "每行：工位X,工位Y[,设备角度]。自动采集时按顺序与每次采集到的图像点配对。")),
            Hidden(ParameterDefinition.Multiline(SamplesKey, "已采集图像点", string.Empty,
                "运行时自动累计，每行：图像X,图像Y[,角度]。")),
            Hidden(ParameterDefinition.Boolean(SaveMatrixKey, "保存矩阵文件", true)),
            Hidden(ParameterDefinition.File(MatrixPathKey, "矩阵文件路径", "留空则保存到应用数据目录")),
            Hidden(ParameterDefinition.Text(UnitKey, "工位单位", "mm")),
            Hidden(ParameterDefinition.Number(MaxRmseKey, "残差上限", 0.5, 0, 10_000, 0.01, "mm"))
        }
    };

    public static string DefaultPairsText
        => string.Join(Environment.NewLine,
            "0,0,0,0",
            "100,0,100,0",
            "200,0,200,0",
            "0,100,0,100",
            "100,100,100,100",
            "200,100,200,100",
            "0,200,0,200",
            "100,200,100,200",
            "200,200,200,200");

    public static string DefaultTargetsText
        => string.Join(Environment.NewLine,
            "0,0",
            "100,0",
            "200,0",
            "0,100",
            "100,100",
            "200,100",
            "0,200",
            "100,200",
            "200,200");

    public static int ExpectedCount(string? mode)
        => string.Equals(mode?.Trim(), TwelvePointMode, StringComparison.Ordinal) ? 12 : 9;

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var mode = context.Parameters.GetString(ModeKey, "九点").Trim();
        var expected = ExpectedCount(mode);
        var autoCapture = context.Parameters.GetBool(AutoCaptureKey, false);
        var unit = context.Parameters.GetString(UnitKey, "mm");

        List<CalibrationPair> used;
        string status;
        var capturedCount = 0;

        if (autoCapture)
        {
            var samples = ParseSamplePoints(context.Parameters.GetString(SamplesKey));
            var capture = TryReadPoint(context.GetInput("Points") ?? context.GetInput("Data"),
                context.Parameters.GetString(AutoSourceKey, "自动"));

            if (capture.HasValue)
            {
                samples.Add(capture.Value);
                // 采集结果写回节点参数，下一次运行接着累计，直到达到 9/12 组。
                context.Node.Parameters[SamplesKey] = FormatSamples(samples);
            }

            capturedCount = samples.Count;
            if (samples.Count < expected)
            {
                var pending = status = $"已采集 {samples.Count}/{expected} 组，请移动工位后再次运行。";
                var passthrough = context.GetInput("Image") switch
                {
                    Mat mat => (object?)new OpenCvImagePayload(mat),
                    var other => other
                };

                context.Report((double)samples.Count / expected);
                return Task.FromResult(NodeResult.Ok(
                    new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Image"] = passthrough,
                        ["Matrix"] = string.Empty,
                        ["Angle"] = 0d,
                        ["Scale"] = 1d,
                        ["RMSE"] = 0d,
                        ["PointCount"] = (double)samples.Count,
                        ["Passed"] = 0d,
                        ["Status"] = pending
                    },
                    passthrough,
                    new Dictionary<string, double>
                    {
                        ["PointCount"] = samples.Count,
                        ["Expected"] = expected,
                        ["Passed"] = 0
                    }));
            }

            var targets = ParseTargets(context.Parameters.GetString(TargetsKey));
            if (targets.Count < expected)
            {
                return Task.FromResult(Fail(
                    $"自动采集需要 {expected} 个工位点，当前只有 {targets.Count} 个。请在标定界面补全工位点。"));
            }

            used = new List<CalibrationPair>(expected);
            for (var i = 0; i < expected; i++)
            {
                var sample = samples[i];
                var target = targets[i];
                used.Add(new CalibrationPair(
                    sample.ImageX,
                    sample.ImageY,
                    target.StationX,
                    target.StationY,
                    sample.AngleDegrees ?? target.AngleDegrees));
            }

            status = $"标定完成（自动采集 {used.Count} 组）";
        }
        else
        {
            var pairs = ParseInputPairs(context.GetInput("Points"))
                        ?? CalibrationMatrix.ParsePairs(context.Parameters.GetString(PairsKey));

            if (pairs.Count < expected)
            {
                return Task.FromResult(Fail(
                    $"{mode}标定需要至少 {expected} 组对应点，当前只有 {pairs.Count} 组。"));
            }

            used = pairs.Take(expected).ToList();
            status = $"标定完成（手工 {used.Count} 组）";
        }

        var matrix = CalibrationMatrix.SolveAffine(
            used,
            string.Equals(mode, TwelvePointMode, StringComparison.Ordinal) ? "twelve-point-affine" : "nine-point-affine",
            unit);
        if (matrix is null)
        {
            return Task.FromResult(Fail("对应点分布过于集中或共线，无法解算标定矩阵。"));
        }

        var rmse = matrix.ComputeRmse(used);
        var maxRmse = context.Parameters.GetDouble(MaxRmseKey, 0.5);
        var passed = rmse <= maxRmse ? 1d : 0d;

        // 十二点模式：额外 3 个旋转点提供设备角度，换算成相对矩阵方向的旋转偏置。
        var rotationOffset = ComputeRotationOffset(used, matrix.AngleDegrees);
        var matrixJson = matrix.ToJson();

        string? savedPath = null;
        if (context.Parameters.GetBool(SaveMatrixKey, true))
        {
            savedPath = context.Parameters.GetString(MatrixPathKey).Trim();
            if (string.IsNullOrWhiteSpace(savedPath))
            {
                savedPath = Path.Combine(AppContext.BaseDirectory, "calibration", $"calibration_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            }

            try
            {
                matrix.Save(savedPath);
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail($"标定矩阵保存失败：{ex.Message}"));
            }
        }

        var image = context.GetInput("Image") switch
        {
            Mat mat => new OpenCvImagePayload(mat),
            _ => context.GetInput("Image")
        };

        if (context.Parameters.GetBool(AutoCaptureKey, false) && image is OpenCvImagePayload payload)
        {
            DrawPairs(payload.Mat, used, matrix);
        }

        context.SharedState[RunSharedKeys.CalibrationMatrix] = matrixJson;
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Angle"] = matrix.AngleDegrees,
            ["Scale"] = matrix.Scale,
            ["RMSE"] = rmse,
            ["PointCount"] = used.Count,
            ["Expected"] = expected,
            ["Captured"] = capturedCount,
            ["Passed"] = passed,
            ["RotationOffset"] = rotationOffset
        };

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = image,
                ["Matrix"] = matrixJson,
                ["Angle"] = matrix.AngleDegrees,
                ["Scale"] = matrix.Scale,
                ["RMSE"] = rmse,
                ["PointCount"] = used.Count,
                ["Passed"] = passed,
                ["Status"] = status,
                ["MatrixPath"] = savedPath ?? string.Empty
            },
            image,
            metrics));
    }

        /// <summary>从上游结构化结果读取图像中心点与角度。支持 VisionResultData、PointData、GeometryData 与它们的列表。</summary>
    private static CalibrationPair? TryReadPoint(object? value, string source)
    {
        foreach (var candidate in Flatten(value))
        {
            switch (candidate)
            {
                case VisionResultData result:
                {
                    var isMatch = result.Kind.Contains("contour", StringComparison.OrdinalIgnoreCase)
                                  || result.Kind.Contains("template", StringComparison.OrdinalIgnoreCase)
                                  || result.Kind.Contains("match", StringComparison.OrdinalIgnoreCase)
                                  || result.Kind.Contains("presence", StringComparison.OrdinalIgnoreCase);

                    if (source == "轮廓匹配" && !isMatch)
                    {
                        continue;
                    }

                    if (source == "ROI 中心")
                    {
                        if (result.Roi is not null)
                        {
                            return new CalibrationPair(result.Roi.Center.X, result.Roi.Center.Y, 0, 0, result.Angle);
                        }
                    }
                    else
                    {
                        if (result.Center is not null || result.Roi is not null)
                        {
                            return new CalibrationPair(result.X, result.Y, 0, 0, result.Angle);
                        }
                    }

                    var item = result.Items.FirstOrDefault(i => i.Center is not null);
                    if (item?.Center is not null)
                    {
                        return new CalibrationPair(item.Center.X, item.Center.Y, 0, 0, item.Angle);
                    }

                    continue;
                }

                case PointData point:
                    return new CalibrationPair(point.X, point.Y, 0, 0);

                case GeometryData geometry:
                    return new CalibrationPair(geometry.X, geometry.Y, 0, 0, geometry.Angle);

                case IImagePayload:
                    continue;

                case string text when !string.IsNullOrWhiteSpace(text):
                {
                    var parsed = ParseSamplePoint(text);
                    if (parsed.HasValue)
                    {
                        return parsed;
                    }

                    continue;
                }
            }
        }

        return null;
    }

    private static IEnumerable<object?> Flatten(object? value)
    {
        if (value is null)
        {
            yield break;
        }

        if (value is IEnumerable enumerable and not string)
        {
            foreach (var item in enumerable)
            {
                foreach (var nested in Flatten(item))
                {
                    yield return nested;
                }
            }

            yield break;
        }

        yield return value;
    }

    private static List<CalibrationPair> ParseTargets(string? text)
    {
        var targets = new List<CalibrationPair>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return targets;
        }

        foreach (var raw in text.Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2
                || !TryParse(parts[0], out var sx)
                || !TryParse(parts[1], out var sy))
            {
                continue;
            }

            double? angle = parts.Length >= 3 && TryParse(parts[2], out var a) ? a : null;
            targets.Add(new CalibrationPair(0, 0, sx, sy, angle));
        }

        return targets;
    }

    private static List<CalibrationPair> ParseSamplePoints(string? text)
    {
        var samples = new List<CalibrationPair>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return samples;
        }

        foreach (var raw in text.Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parsed = ParseSamplePoint(raw);
            if (parsed.HasValue)
            {
                samples.Add(parsed.Value);
            }
        }

        return samples;
    }

    private static CalibrationPair? ParseSamplePoint(string text)
    {
        var parts = text.Trim().Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2
            || !TryParse(parts[0], out var x)
            || !TryParse(parts[1], out var y))
        {
            return null;
        }

        double? angle = parts.Length >= 3 && TryParse(parts[2], out var a) ? a : null;
        return new CalibrationPair(x, y, 0, 0, angle);
    }

    public static string FormatSamples(IEnumerable<CalibrationPair> samples)
        => string.Join(Environment.NewLine, samples.Select(p => p.AngleDegrees.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{p.ImageX:0.###},{p.ImageY:0.###},{p.AngleDegrees.Value:0.###}")
            : string.Create(CultureInfo.InvariantCulture, $"{p.ImageX:0.###},{p.ImageY:0.###}")));

    private static bool TryParse(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static ParameterDefinition Hidden(ParameterDefinition parameter)
    {
        parameter.Hidden = true;
        return parameter;
    }

    private static double ComputeRotationOffset(IReadOnlyList<CalibrationPair> pairs, double matrixAngle)
    {
        var angles = pairs.Where(p => p.AngleDegrees.HasValue).Select(p => p.AngleDegrees!.Value).ToList();
        if (angles.Count == 0)
        {
            return 0;
        }

        // 角度是周期量，用圆周平均避免跨 ±180° 时取错均值。
        var radians = angles.Select(a => (a - matrixAngle) * Math.PI / 180d).ToList();
        var sin = radians.Sum(Math.Sin);
        var cos = radians.Sum(Math.Cos);
        return Math.Atan2(sin, cos) * 180d / Math.PI;
    }

    private static void DrawPairs(Mat image, IReadOnlyList<CalibrationPair> pairs, CalibrationMatrix matrix)
    {
        foreach (var pair in pairs)
        {
            var source = new Point((int)Math.Round(pair.ImageX), (int)Math.Round(pair.ImageY));
            if (source.X < 0 || source.Y < 0 || source.X >= image.Width || source.Y >= image.Height)
            {
                continue;
            }

            Cv2.Circle(image, source, 4, new Scalar(80, 230, 120), -1, LineTypes.AntiAlias);
            Cv2.PutText(image,
                $"{matrix.Map(pair.ImageX, pair.ImageY).X:0.#},{matrix.Map(pair.ImageX, pair.ImageY).Y:0.#}",
                new Point(source.X + 5, Math.Max(12, source.Y - 5)),
                HersheyFonts.HersheyPlain, 0.5, new Scalar(220, 240, 255), 1, LineTypes.AntiAlias);
        }
    }

    private static List<CalibrationPair>? ParseInputPairs(object? value)
    {
        if (value is null)
        {
            return null;
        }

        var text = value as string ?? JsonSerializer.Serialize(value);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parsed = CalibrationMatrix.ParsePairs(text);
        if (parsed.Count > 0)
        {
            return parsed;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var pairs = new List<CalibrationPair>();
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
                        pairs.Add(new CalibrationPair(
                            values[0], values[1], values[2], values[3],
                            values.Length >= 5 ? values[4] : null));
                    }
                }
                else if (element.ValueKind == JsonValueKind.Object)
                {
                    var ix = Read(element, "x", "imageX");
                    var iy = Read(element, "y", "imageY");
                    var sx = Read(element, "stationX", "robotX");
                    var sy = Read(element, "stationY", "robotY");
                    var angle = Read(element, "angle", "angleDegrees");
                    if (ix.HasValue && iy.HasValue && sx.HasValue && sy.HasValue)
                    {
                        pairs.Add(new CalibrationPair(ix.Value, iy.Value, sx.Value, sy.Value, angle));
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

    private static double? Read(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String
                && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        return null;
    }
}