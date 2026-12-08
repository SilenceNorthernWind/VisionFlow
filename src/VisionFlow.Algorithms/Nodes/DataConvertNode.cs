using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 数据转换：把上游数值与视觉结构化结果解析/转换为供下游节点直接使用的内部数据类型。
/// </summary>
[AlgorithmNode("data.convert")]
public sealed class DataConvertNode : AlgorithmNodeBase
{
    public const string AutoType = "自动推断";
    public const string NumberType = "数值";
    public const string IntegerType = "整数";
    public const string TextType = "文本";
    public const string BooleanType = "布尔";
    public const string PointType = "点位";
    public const string PoseType = "位姿";
    public const string GeometryType = "几何";
    public const string MeasurementType = "测量结果";
    public const string ColorType = "颜色";
    public const string BlobType = "Blob";
    public const string TextResultType = "文本结果";
    public const string AggregateType = "结构化整体类";
    public const string ScoreType = "得分";
    public const string RoiCenterType = "ROI中心点";
    public const string CenterXType = "中心X";
    public const string CenterYType = "中心Y";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        Converters = { new JsonStringEnumConverter() }
    };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "data.convert",
        DisplayName = "数据转换",
        Category = "数据",
        Description = "把数值、VisionResult、Geometry 等内部数据转换为供下游节点使用的内部类型，并可提取得分、中心点和 ROI 中心。",
        Icon = "SwapHorizontal",
        AccentColor = "#7986CB",
        Inputs = new List<PortDefinition>
        {
            new("Input", "输入", "Any", true),
            new("B", "附加输入 B", "Any", true),
            new("C", "附加输入 C", "Any", true),
            new("D", "附加输入 D", "Any", true),
            new("E", "附加输入 E", "Any", true),
            new("F", "附加输入 F", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Value", "转换结果", "Any"),
            new("Text", "结果文本", "Text"),
            new("Success", "成功", "Text"),
            // 整体类模式下，每个输入槽位单独输出一份结果，下游可按需只取其中某一个 VisionResult。
            new("Result1", "结果1（Input）", "Any"),
            new("Result2", "结果2（B）", "Any"),
            new("Result3", "结果3（C）", "Any"),
            new("Result4", "结果4（D）", "Any"),
            new("Result5", "结果5（E）", "Any"),
            new("Result6", "结果6（F）", "Any")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("TargetType", "目标类型", new[]
            {
                AutoType, NumberType, IntegerType, TextType, BooleanType, PointType, PoseType, GeometryType,
                MeasurementType, ColorType, BlobType, TextResultType, AggregateType,
                ScoreType, RoiCenterType, CenterXType, CenterYType
            }, AutoType, "选择目标内部类型；得分与中心字段可直接从 VisionResult、Geometry、Measurement 等结构化结果提取。整体类可打包 Input 与 B~F。"),
            ParameterDefinition.Text("Constant", "常量值（未接输入）", "0",
                "Input 未连接时作为转换源，便于离线测试或固定值传递。"),
            ParameterDefinition.Integer("Digits", "小数位数", 3, 0, 9, 1),
            ParameterDefinition.Text("LowerLimit", "测量下限", "0", "转换为测量结果时使用。"),
            ParameterDefinition.Text("UpperLimit", "测量上限", "0", "转换为测量结果时使用；上限大于下限时参与合格判定。"),
            ParameterDefinition.Boolean("KeepEmpty", "保留空值字段", false,
                "整体类中是否包含未连接或为空的输入字段。")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var digits = Math.Clamp(context.Parameters.GetInt("Digits", 3), 0, 9);
        var target = context.Parameters.GetString("TargetType", AutoType).Trim();
        var inputs = CollectInputs(context, context.Parameters.GetBool("KeepEmpty", false));

        var raw = inputs.TryGetValue("Input", out var primary)
            ? primary
            : context.Parameters.GetString("Constant", "0");

        object? value;
        try
        {
            value = target switch
            {
                NumberType => ToNumber(raw),
                ScoreType => ToScore(raw),
                CenterXType => ToRoiCenter(raw)?.X
                    ?? throw new InvalidOperationException("无法从输入读取中心 X 坐标。"),
                CenterYType => ToRoiCenter(raw)?.Y
                    ?? throw new InvalidOperationException("无法从输入读取中心 Y 坐标。"),
                IntegerType => ToInteger(raw),
                TextType => FormatText(raw, digits),
                BooleanType => ToBoolean(raw),
                PointType => ToPoint(raw) ?? throw new InvalidOperationException("无法转换为点位，请提供 x,y 文本、点位或几何数据。"),
                PoseType => ToPose(raw) ?? throw new InvalidOperationException("无法转换为位姿，请提供 VisionResult、几何、点位、Pose 对象或包含 x/y/angle 的 JSON。"),
                RoiCenterType => ToRoiCenter(raw) ?? throw new InvalidOperationException("无法从输入读取 ROI 中心点。"),
                GeometryType => ToGeometry(raw) ?? throw new InvalidOperationException("无法转换为几何数据。"),
                MeasurementType => ToMeasurement(raw, context, digits),
                ColorType => ToColor(raw) ?? throw new InvalidOperationException("无法转换为颜色，请提供 #RRGGBB 或 b,g,r 文本。"),
                BlobType => ToBlob(raw),
                TextResultType => ToTextData(raw, digits),
                AggregateType => ToAggregate(inputs, digits),
                _ => AutoConvert(raw)
            };
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"数据转换失败：{ex.Message}"));
        }

        var text = value switch
        {
            null => string.Empty,
            TextData textData => textData.Text,
            AggregateData aggregate => aggregate.ToString(),
            _ => FormatText(value, digits)
        };

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["InputCount"] = inputs.Values.Count(v => v is not null),
            ["TargetKind"] = TargetKind(target)
        };

        if (TryNumeric(value, out var number))
        {
            metrics["Result"] = number;
        }

        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Value"] = value,
            ["Text"] = text,
            ["Success"] = "true"
        };

        // 无论当前目标类型是什么，都把每个输入槽位原样转出，
        // 选择“结构化整体类”后下游即可从结果1~结果6 中单独接入某一个 VisionResult。
        var slots = new[] { "Input", "B", "C", "D", "E", "F" };
        for (var i = 0; i < slots.Length; i++)
        {
            outputs[$"Result{i + 1}"] = inputs.TryGetValue(slots[i], out var slotValue) ? slotValue : null;
        }

        return Task.FromResult(NodeResult.Ok(outputs, null, metrics));
    }

    private static Dictionary<string, object?> CollectInputs(NodeExecutionContext context, bool keepEmpty)
    {
        var names = new[] { "Input", "B", "C", "D", "E", "F" };
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var value = context.GetInput(name);
            if (value is null && !keepEmpty)
            {
                continue;
            }

            result[name] = value;
        }

        return result;
    }

    private static object? AutoConvert(object? value)
        => value switch
        {
            null => null,
            NodeData data => data,
            bool flag => flag,
            byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => value,
            _ when TryNumeric(value, out var number) => number,
            string text => text,
            _ => FormatText(value, 3)
        };

    private static double ToNumber(object? value)
        => TryNumeric(value, out var number)
            ? number
            : throw new InvalidOperationException($"无法从“{Describe(value)}”读取数值。");

    private static double ToScore(object? value)
    {
        switch (value)
        {
            case VisionResultData vision:
                return vision.Score;
            case GeometryData geometry when TryReadStructuredNumber(geometry.Details, out var geometryScore,
                "score", "confidence"):
                return geometryScore;
            case MeasurementData measurement:
                return measurement.Value;
            case TextData text:
                return text.Score;
            case ColorData color:
                return color.Brightness;
            case BlobData blob:
                return blob.Count;
            case NodeData data:
                if (TryReadStructuredNumber(data.ToMetrics(), out var metricScore, "score", "confidence"))
                {
                    return metricScore;
                }
                break;
        }

        return TryReadStructuredNumber(value, out var score, "score", "confidence", "similarity")
            ? score
            : ToNumber(value);
    }

    private static PointData? ToRoiCenter(object? value)
        => value switch
        {
            VisionResultData vision => vision.Roi?.Center ?? vision.Center,
            GeometryData geometry => new PointData(geometry.X, geometry.Y),
            AggregateData aggregate => aggregate.Values.FirstOrDefault(pair =>
                string.Equals(pair.Key, "RoiCenter", StringComparison.OrdinalIgnoreCase)
                || string.Equals(pair.Key, "ROI中心点", StringComparison.OrdinalIgnoreCase)
                || string.Equals(pair.Key, "ROI", StringComparison.OrdinalIgnoreCase)).Value is { } pointValue
                ? PointData.Parse(pointValue)
                : null,
            _ => PointData.Parse(value)
        };

    private static long ToInteger(object? value)
        => (long)Math.Round(ToNumber(value), MidpointRounding.AwayFromZero);

    private static bool ToBoolean(object? value)
    {
        switch (value)
        {
            case null:
                return false;
            case bool flag:
                return flag;
            case string text:
                var trimmed = text.Trim();
                if (bool.TryParse(trimmed, out var parsed))
                {
                    return parsed;
                }

                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
                {
                    return Math.Abs(numeric) > 1e-9;
                }

                return trimmed.Length > 0
                       && !string.Equals(trimmed, "否", StringComparison.Ordinal)
                       && !string.Equals(trimmed, "失败", StringComparison.Ordinal)
                       && !string.Equals(trimmed, "不合格", StringComparison.Ordinal);
            default:
                return TryNumeric(value, out var number) && Math.Abs(number) > 1e-9;
        }
    }

    private static bool TryReadStructuredNumber(object? value, out double number, params string[] names)
    {
        switch (value)
        {
            case IReadOnlyDictionary<string, double> metrics:
                foreach (var name in names)
                {
                    var match = metrics.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(match.Key))
                    {
                        number = match.Value;
                        return true;
                    }
                }
                break;
            case IDictionary<string, object?> values:
                foreach (var name in names)
                {
                    var match = values.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(match.Key) && TryNumeric(match.Value, out number))
                    {
                        return true;
                    }
                }
                break;
            case JsonElement element when element.ValueKind == JsonValueKind.Object:
                foreach (var name in names)
                {
                    if (element.EnumerateObject().FirstOrDefault(property =>
                            string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.Number } property
                        && property.Value.TryGetDouble(out number))
                    {
                        return true;
                    }
                }
                break;
            case string text when !string.IsNullOrWhiteSpace(text):
                try
                {
                    using var document = JsonDocument.Parse(text);
                    return TryReadStructuredNumber(document.RootElement, out number, names);
                }
                catch (JsonException)
                {
                    break;
                }
        }

        number = 0;
        return false;
    }

    private static PointData? ToPoint(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case PointData point:
                return point;
            case GeometryData geometry:
                return new PointData(geometry.X, geometry.Y);
            case VisionResultData vision:
                return vision.Point;
            case AggregateData aggregate:
                return aggregate.Values.FirstOrDefault(pair =>
                    string.Equals(pair.Key, "ROI", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pair.Key, "Center", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pair.Key, "Point", StringComparison.OrdinalIgnoreCase)).Value is { } pointValue
                    ? PointData.Parse(pointValue)
                    : null;
            case MeasurementData measurement:
                return new PointData(measurement.Value, 0);
            case string text:
                return PointData.Parse(text);
        }

        if (TryNumeric(value, out var number))
        {
            return new PointData(number, 0);
        }

        return PointData.Parse(value);
    }

    private static PoseData? ToPose(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case PoseData pose:
                return pose;
            case VisionResultData vision:
                return new PoseData(vision.X, vision.Y, vision.Angle, vision.Scale);
            case GeometryData geometry:
                return new PoseData(geometry.X, geometry.Y, geometry.Angle);
            case PointData point:
                return new PoseData(point.X, point.Y);
            case PoseOffset offset:
                return new PoseData(offset.DeltaX, offset.DeltaY, offset.AngleDegrees, offset.Scale);
            case MeasurementData measurement:
                return new PoseData(measurement.Value, 0);
            case AggregateData aggregate:
            {
                var inner = aggregate.Values.FirstOrDefault(pair =>
                    string.Equals(pair.Key, "Pose", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pair.Key, "位姿", StringComparison.OrdinalIgnoreCase)).Value;
                if (inner is not null)
                {
                    return ToPose(inner);
                }

                break;
            }
        }

        if (TryReadStructuredNumber(value, out var x, "x", "X", "cx", "centerX", "deltaX")
            && TryReadStructuredNumber(value, out var y, "y", "Y", "cy", "centerY", "deltaY"))
        {
            var angle = TryReadStructuredNumber(value, out var readAngle,
                "angle", "Angle", "angleDegrees", "rotation", "theta")
                ? readAngle
                : 0;
            var scale = TryReadStructuredNumber(value, out var readScale, "scale", "Scale")
                ? readScale
                : 1;
            return new PoseData(x, y, angle, scale);
        }

        if (value is string text)
        {
            var parts = text.Trim('(', ')', '[', ']')
                .Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2
                && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var textX)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var textY))
            {
                var textAngle = parts.Length >= 3
                                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var angleValue)
                    ? angleValue
                    : 0;
                var textScale = parts.Length >= 4
                                && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var scaleValue)
                    ? scaleValue
                    : 1;
                return new PoseData(textX, textY, textAngle, textScale);
            }
        }

        return null;
    }

    private static GeometryData? ToGeometry(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case GeometryData geometry:
                return geometry;
            case PointData point:
                return GeometryData.Point(point.X, point.Y);
            case VisionResultData vision:
                return GeometryData.Point(vision.X, vision.Y, vision.Roi is null
                    ? "{}"
                    : $"{{\"width\":{vision.Roi.Width.ToString(CultureInfo.InvariantCulture)},\"height\":{vision.Roi.Height.ToString(CultureInfo.InvariantCulture)}}}");
        }

        if (TryNumeric(value, out var number))
        {
            return GeometryData.Point(number, 0);
        }

        return GeometryData.Parse(value);
    }

    private static MeasurementData ToMeasurement(object? value, NodeExecutionContext context, int digits)
    {
        if (value is MeasurementData measurement)
        {
            return measurement;
        }

        var number = ToNumber(value);
        var lower = ParseNumber(context.Parameters.GetString("LowerLimit"), 0);
        var upper = ParseNumber(context.Parameters.GetString("UpperLimit"), 0);
        var passed = upper > lower ? number >= lower && number <= upper : true;

        return new MeasurementData
        {
            SourceNodeId = context.Node.Id,
            SourceNodeName = context.Node.Name,
            MeasureType = "转换测量",
            Value = number,
            Min = lower,
            Max = upper,
            Unit = "px",
            Passed = passed,
            Details = number.ToString("0." + new string('#', digits), CultureInfo.InvariantCulture)
        };
    }

    private static ColorData? ToColor(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case ColorData color:
                return color;
            case VisionResultData vision:
                return new ColorData
                {
                    SourceNodeId = vision.SourceNodeId,
                    SourceNodeName = vision.SourceNodeName,
                    Hex = string.Empty,
                    Brightness = vision.Score,
                    Area = vision.Roi is null ? 0 : vision.Roi.Width * vision.Roi.Height
                };
            case string text:
                return ParseColorText(text);
        }

        return TryNumeric(value, out var number)
            ? new ColorData { Brightness = number }
            : null;
    }

    private static ColorData? ParseColorText(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('#') && (trimmed.Length == 7 || trimmed.Length == 9))
        {
            var hex = trimmed.Length == 9 ? "#" + trimmed[3..] : trimmed;
            if (int.TryParse(hex[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            {
                var r = (rgb >> 16) & 0xFF;
                var g = (rgb >> 8) & 0xFF;
                var b = rgb & 0xFF;
                return new ColorData
                {
                    Hex = hex,
                    R = r,
                    G = g,
                    B = b,
                    Brightness = 0.299 * r + 0.587 * g + 0.114 * b
                };
            }
        }

        var parts = trimmed.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pb)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pg)
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var pr))
        {
            return new ColorData
            {
                Hex = $"#{Clamp255(pr):X2}{Clamp255(pg):X2}{Clamp255(pb):X2}",
                B = pb,
                G = pg,
                R = pr,
                Brightness = 0.299 * pr + 0.587 * pg + 0.114 * pb
            };
        }

        return null;
    }

    private static int Clamp255(double value) => (int)Math.Clamp(Math.Round(value), 0, 255);

    private static BlobData ToBlob(object? value)
    {
        if (value is BlobData blob)
        {
            return blob;
        }

        var number = ToNumber(value);
        var count = Math.Max(0, (int)Math.Round(number));
        return new BlobData
        {
            Count = count,
            TotalArea = number,
            MaxArea = number,
            Passed = count > 0
        };
    }

    private static TextData ToTextData(object? value, int digits)
    {
        if (value is TextData textData)
        {
            return textData;
        }

        var text = FormatText(value, digits);
        return new TextData
        {
            Text = text,
            Score = TryNumeric(value, out var score) ? score : 0,
            RegionCount = string.IsNullOrEmpty(text) ? 0 : 1,
            Passed = text.Length > 0
        };
    }

    private static AggregateData ToAggregate(IReadOnlyDictionary<string, object?> inputs, int digits)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in inputs)
        {
            values[key] = value switch
            {
                null => null,
                NodeData data => data,
                PointData point => point,
                _ when TryNumeric(value, out var number) => number,
                _ => FormatText(value, digits)
            };
        }

        return new AggregateData
        {
            Values = values,
            Format = SafeJson(values)
        };
    }

    /// <summary>格式化结构化整体类；图像只保留尺寸，避免将图像数据展开到文本中。</summary>
    private static string SafeJson(object? value)
    {
        if (value is null)
        {
            return "null";
        }

        if (value is IImagePayload image)
        {
            return $"{{\"type\":\"Image\",\"width\":{image.Width},\"height\":{image.Height},\"channels\":{image.Channels}}}";
        }

        if (value is string text)
        {
            return JsonSerializer.Serialize(text, JsonOptions);
        }

        if (value is AggregateData aggregate)
        {
            return aggregate.Format;
        }

        switch (value)
        {
            case GeometryData geometry:
                return JsonSerializer.Serialize(geometry.ToJsonObject(), JsonOptions);
            case PointData point:
                return JsonSerializer.Serialize(new { x = point.X, y = point.Y }, JsonOptions);
            case MeasurementData measurement:
                return JsonSerializer.Serialize(new
                {
                    type = measurement.MeasureType,
                    value = measurement.Value,
                    min = measurement.Min,
                    max = measurement.Max,
                    unit = measurement.Unit,
                    passed = measurement.Passed
                }, JsonOptions);
            case ColorData color:
                return JsonSerializer.Serialize(new
                {
                    hex = color.Hex,
                    b = color.B,
                    g = color.G,
                    r = color.R,
                    brightness = color.Brightness,
                    area = color.Area
                }, JsonOptions);
            case BlobData blob:
                return JsonSerializer.Serialize(new
                {
                    count = blob.Count,
                    totalArea = blob.TotalArea,
                    maxArea = blob.MaxArea,
                    passed = blob.Passed,
                    items = blob.Items
                }, JsonOptions);
            case TextData textData:
                return JsonSerializer.Serialize(new
                {
                    text = textData.Text,
                    score = textData.Score,
                    regionCount = textData.RegionCount,
                    passed = textData.Passed,
                    regions = textData.Regions
                }, JsonOptions);
            case VisionResultData vision:
                return JsonSerializer.Serialize(new
                {
                    kind = vision.Kind,
                    label = vision.Label,
                    x = vision.X,
                    y = vision.Y,
                    score = vision.Score,
                    angle = vision.Angle,
                    scale = vision.Scale,
                    count = vision.Count,
                    passed = vision.Passed,
                    text = vision.Text,
                    roi = vision.Roi,
                    metrics = vision.Metrics
                }, JsonOptions);
        }

        try
        {
            return JsonSerializer.Serialize(value, value.GetType(), JsonOptions);
        }
        catch
        {
            return JsonSerializer.Serialize(FormatText(value, 3), JsonOptions);
        }
    }

    private static string FormatText(object? value, int digits)
    {
        switch (value)
        {
            case null:
                return string.Empty;
            case TextData textData:
                return textData.Text;
            case AggregateData aggregate:
                return aggregate.ToString();
            case double d:
                return d.ToString("0." + new string('#', digits), CultureInfo.InvariantCulture);
            case float f:
                return f.ToString("0." + new string('#', digits), CultureInfo.InvariantCulture);
            case decimal m:
                return m.ToString("0." + new string('#', digits), CultureInfo.InvariantCulture);
            case IImagePayload image:
                return $"图像 {image.Width}×{image.Height}×{image.Channels}";
            case IEnumerable enumerable when value is not string:
                return string.Join("; ", enumerable.Cast<object?>().Select(item => FormatText(item, digits)));
            default:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }

    private static bool TryNumeric(object? value, out double number)
    {
        switch (value)
        {
            case double d: number = d; return true;
            case float f: number = f; return true;
            case decimal m: number = (double)m; return true;
            case byte b: number = b; return true;
            case sbyte sb: number = sb; return true;
            case short s: number = s; return true;
            case ushort us: number = us; return true;
            case int i: number = i; return true;
            case uint ui: number = ui; return true;
            case long l: number = l; return true;
            case ulong ul: number = ul; return true;
            case bool flag: number = flag ? 1 : 0; return true;
            case PointData point: number = point.X; return true;
            case GeometryData geometry: number = geometry.X; return true;
            case VisionResultData vision: number = vision.Score; return true;
            case MeasurementData measurement: number = measurement.Value; return true;
            case ColorData color: number = color.Brightness; return true;
            case BlobData blob: number = blob.Count; return true;
            case TextData textData:
                if (double.TryParse(textData.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var textNumber))
                {
                    number = textNumber;
                    return true;
                }

                number = textData.Score;
                return true;
            case string text when double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                number = parsed;
                return true;
            case string text:
                var parsedPoint = PointData.Parse(text);
                if (parsedPoint is not null)
                {
                    number = parsedPoint.X;
                    return true;
                }

                var parsedGeometry = GeometryData.Parse(text);
                if (parsedGeometry is not null)
                {
                    number = parsedGeometry.X;
                    return true;
                }

                number = 0;
                return false;
            default:
                number = 0;
                return false;
        }
    }

    private static double ParseNumber(string? text, double fallback)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static string Describe(object? value)
        => value is null ? "null" : value.GetType().Name;

    private static double TargetKind(string target)
        => target switch
        {
            NumberType => 1,
            IntegerType => 2,
            TextType => 3,
            BooleanType => 4,
            PointType or RoiCenterType => 5,
            GeometryType => 6,
            MeasurementType => 7,
            ColorType => 8,
            BlobType => 9,
            TextResultType => 10,
            AggregateType => 11,
            ScoreType => 12,
            CenterXType => 14,
            CenterYType => 15,
            PoseType => 16,
            _ => 0
        };
}
