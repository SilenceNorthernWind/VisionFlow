using System.Globalization;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Scripting;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 数据处理：A~F 六个数值输入（未接线时使用常量），通过一个数学公式框完成任意组合运算。
/// 例如 (A+B+C+D)/4 取平均、Math.Abs(F+G)、Math.Sqrt(A*A+B*B) 等。
/// </summary>
[AlgorithmNode("data.calculate")]
public sealed class DataCalculateNode : AlgorithmNodeBase
{
    public const string DefaultExpression = "(A+B+C+D)/4";

    private static readonly string[] VariableNames = { "A", "B", "C", "D", "E", "F" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "data.calculate",
        DisplayName = "数据计算",
        Category = "数据",
        Description = "对 A~F 六个输入按数学公式计算；点位输入可直接用 A.x / A.y 或 Distance(A,B)、DeltaX(A,B)、AngleDeg(A,B) 计算。",
        Icon = "Calculator",
        AccentColor = "#26A69A",
        Inputs = new List<PortDefinition>
        {
            new("A", "数值 A", "Any", true),
            new("B", "数值 B", "Any", true),
            new("C", "数值 C", "Any", true),
            new("D", "数值 D", "Any", true),
            new("E", "数值 E", "Any", true),
            new("F", "数值 F", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Value", "结果", "Number"),
            new("Text", "结果文本", "Text"),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Multiline("Expression", "计算公式", DefaultExpression,
                "变量 A~F 对应六个输入；点位可用 A.x/A.y；支持 Distance(A,B)、DeltaX/DeltaY、AngleDeg(A,B)，以及 Math.Abs/Math.Sqrt/Math.Log/Math.Pow/Math.Min/Math.Max 等函数。"),
            ParameterDefinition.Text("ConstantA", "常量 A", "0", "输入 A 未连线时使用"),
            ParameterDefinition.Text("ConstantB", "常量 B", "0", "输入 B 未连线时使用"),
            ParameterDefinition.Text("ConstantC", "常量 C", "0", "输入 C 未连线时使用"),
            ParameterDefinition.Text("ConstantD", "常量 D", "0", "输入 D 未连线时使用"),
            ParameterDefinition.Text("ConstantE", "常量 E", "0", "输入 E 未连线时使用"),
            ParameterDefinition.Text("ConstantF", "常量 F", "0", "输入 F 未连线时使用"),
            ParameterDefinition.Integer("Digits", "小数位数", 3, 0, 9, 1)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var digits = Math.Clamp(context.Parameters.GetInt("Digits", 3), 0, 9);
        var variables = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var objects = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var invalid = new List<string>();

        foreach (var name in VariableNames)
        {
            if (TryResolve(context, name, variables, objects, out var raw))
            {
                variables.TryAdd(name, 0);
            }
            else
            {
                variables[name] = 0;
                invalid.Add($"{name}={raw}");
            }
        }

        if (invalid.Count > 0)
        {
            return Task.FromResult(NodeResult.Failure(
                "输入不是有效数值。",
                string.Join(", ", invalid)));
        }

        var expression = ResolveExpression(context);

        double result;
        try
        {
            result = ExpressionEvaluator.Evaluate(expression, variables, objects);
        }
        catch (DivideByZeroException ex)
        {
            return Task.FromResult(NodeResult.Failure(ex.Message));
        }
        catch (ExpressionException ex)
        {
            return Task.FromResult(NodeResult.Failure($"公式错误：{ex.Message}", expression));
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"计算失败：{ex.Message}", expression));
        }

        if (double.IsNaN(result) || double.IsInfinity(result))
        {
            return Task.FromResult(NodeResult.Failure("计算结果不是有限数值。"));
        }

        var format = "0." + new string('#', digits);
        var text = result.ToString(format, CultureInfo.InvariantCulture);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["A"] = variables["A"],
            ["B"] = variables["B"],
            ["C"] = variables["C"],
            ["D"] = variables["D"],
            ["E"] = variables["E"],
            ["F"] = variables["F"],
            ["Result"] = result
        };

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Value"] = result,
                ["Text"] = text,
                ["Success"] = "true"
            },
            null,
            metrics));
    }

    private static string ResolveExpression(NodeExecutionContext context)
    {
        var keys = context.Parameters.All.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 新流程会写入 Expression；旧流程只有 Operation，做一次兼容映射。
        if (keys.Contains("Expression"))
        {
            var configured = context.Parameters.GetString("Expression");
            return string.IsNullOrWhiteSpace(configured) ? DefaultExpression : configured.Trim();
        }

        var legacy = context.Parameters.GetString("Operation",
            context.Node.GetParameter("Operation", string.Empty));
        return string.IsNullOrWhiteSpace(legacy) ? DefaultExpression : LegacyExpression(legacy);
    }

    private static string LegacyExpression(string operation)
        => operation.Replace(" ", string.Empty, StringComparison.Ordinal) switch
        {
            "加A+B" => "A+B",
            "减A-B" => "A-B",
            "乘A×B" or "乘A*B" => "A*B",
            "除A÷B" or "除A/B" => "A/B",
            "取模A%B" => "A%B",
            "幂A^B" => "A^B",
            "绝对值|A|" => "Abs(A)",
            "四舍五入" => "Round(A)",
            "向上取整" => "Ceiling(A)",
            "向下取整" => "Floor(A)",
            "平方根√A" => "Sqrt(A)",
            "最大值" => "Max(A,B,C)",
            "最小值" => "Min(A,B,C)",
            "平均值" => "(A+B+C)/3",
            _ => "A+B"
        };

    private static bool TryResolve(
        NodeExecutionContext context,
        string port,
        IDictionary<string, double> variables,
        IDictionary<string, object?> objects,
        out string raw)
    {
        var input = context.GetInput(port);
        if (input is null)
        {
            raw = context.Parameters.GetString($"Constant{port}",
                context.Parameters.GetString($"Operand{port}", "0"));
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var constant)
                || double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out constant))
            {
                variables[port] = constant;
                return true;
            }

            return false;
        }

        raw = Convert.ToString(input, CultureInfo.InvariantCulture) ?? string.Empty;

        var extracted = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (Extract(port, input, extracted))
        {
            foreach (var pair in extracted)
            {
                variables[pair.Key] = pair.Value;
            }

            objects[port] = input;
            return true;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
        {
            variables[port] = value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 把点位 / 几何 / 结构化结果拆成可参与公式的变量：
    /// A 本身取 X 或主值，同时提供 A.x、A.y、A.width、A.angle、A.score 等别名。
    /// </summary>
    private static bool Extract(string name, object input, IDictionary<string, double> map)
    {
        void Put(string suffix, double value) => map[$"{name}{suffix}"] = value;

        switch (input)
        {
            case PointData point:
                map[name] = point.X;
                Put(".x", point.X);
                Put(".y", point.Y);
                return true;

            case PoseData pose:
                map[name] = pose.X;
                Put(".x", pose.X);
                Put(".y", pose.Y);
                Put(".angle", pose.Angle);
                Put(".scale", pose.Scale);
                return true;

            case GeometryData geometry:
                map[name] = geometry.X;
                Put(".x", geometry.X);
                Put(".y", geometry.Y);
                Put(".width", geometry.Width);
                Put(".height", geometry.Height);
                Put(".radius", geometry.Radius);
                Put(".angle", geometry.Angle);
                Put(".length", geometry.Length);
                Put(".area", geometry.Area);
                Put(".count", geometry.Count);
                return true;

            case VisionResultData vision:
                map[name] = vision.X;
                Put(".x", vision.X);
                Put(".y", vision.Y);
                Put(".score", vision.Score);
                Put(".angle", vision.Angle);
                Put(".scale", vision.Scale);
                Put(".count", vision.Count);
                Put(".passed", vision.Passed ? 1 : 0);
                if (vision.Roi is not null)
                {
                    Put(".roiX", vision.Roi.X);
                    Put(".roiY", vision.Roi.Y);
                    Put(".roiWidth", vision.Roi.Width);
                    Put(".roiHeight", vision.Roi.Height);
                }

                return true;

            case MeasurementData measurement:
                map[name] = measurement.Value;
                Put(".value", measurement.Value);
                Put(".passed", measurement.Passed ? 1 : 0);
                return true;

            case ColorData color:
                map[name] = color.Brightness;
                Put(".r", color.R);
                Put(".g", color.G);
                Put(".b", color.B);
                Put(".brightness", color.Brightness);
                Put(".area", color.Area);
                return true;

            case BlobData blob:
                map[name] = blob.Count;
                Put(".count", blob.Count);
                Put(".totalArea", blob.TotalArea);
                Put(".maxArea", blob.MaxArea);
                return true;

            case TextData textData:
                map[name] = textData.Score;
                Put(".score", textData.Score);
                Put(".regionCount", textData.RegionCount);
                Put(".length", textData.Text.Length);
                return true;

            case bool flag:
                map[name] = flag ? 1 : 0;
                return true;

            case double d:
                map[name] = d;
                return true;

            case float f:
                map[name] = f;
                return true;

            case decimal m:
                map[name] = (double)m;
                return true;

            case int i:
                map[name] = i;
                return true;

            case long l:
                map[name] = l;
                return true;

            case string text:
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    map[name] = parsed;
                    return true;
                }

                var parsedPoint = PointData.Parse(text);
                if (parsedPoint is not null)
                {
                    map[name] = parsedPoint.X;
                    Put(".x", parsedPoint.X);
                    Put(".y", parsedPoint.Y);
                    return true;
                }

                var parsedGeometry = GeometryData.Parse(text);
                if (parsedGeometry is not null)
                {
                    map[name] = parsedGeometry.X;
                    Put(".x", parsedGeometry.X);
                    Put(".y", parsedGeometry.Y);
                    Put(".width", parsedGeometry.Width);
                    Put(".height", parsedGeometry.Height);
                    Put(".angle", parsedGeometry.Angle);
                    return true;
                }

                return false;
        }

        return false;
    }
}