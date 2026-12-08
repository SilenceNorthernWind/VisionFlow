using System.Globalization;
using System.Text.RegularExpressions;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 条件判断：比较输入值（或图像）后只激活 True / False 其中一个分支。
/// 未激活的端口会通知调度器跳过对应下游。
/// </summary>
[AlgorithmNode("logic.condition")]
public sealed class ConditionNode : AlgorithmNodeBase
{
    private static readonly string[] Operators =
    {
        "等于", "不等于", "大于", "大于等于", "小于", "小于等于", "包含", "不包含",
        "开头是", "结尾是", "正则匹配", "为空", "非空", "为真", "为假", "有图像"
    };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.condition",
        DisplayName = "条件判断",
        Category = "逻辑",
        Description = "按条件走向不同分支：命中的分支有图像输出，未命中的分支下游会被自动跳过。",
        Icon = "CallSplit",
        AccentColor = "#FFA726",
        Inputs = new List<PortDefinition>
        {
            new("Value", "判断值", "Any", true),
            new("Image", "图像", "Image", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("True", "条件成立", "Image"),
            new("False", "条件不成立", "Image"),
            new("Result", "结果", "Text"),
            new("Message", "说明", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Operator", "比较方式", Operators, "等于"),
            ParameterDefinition.Text("CompareValue", "比较值", "", "数字、文本或 true/false")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var op = context.Parameters.GetString("Operator", "等于");
        var expected = context.Parameters.GetString("CompareValue", string.Empty);

        var value = context.GetInput("Value");
        var image = Passthrough(context.GetInput("Image") ?? (value is Mat ? value : null));
        if (image is null && value is IImagePayload)
        {
            image = value;
        }

        var actual = ToText(value);
        var pass = Evaluate(op, actual, expected, image is not null);

        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Result"] = pass ? "true" : "false",
            ["Message"] = $"条件“{op}”：输入 {Describe(actual)}，比较值 {Describe(expected)} → {(pass ? "成立" : "不成立")}"
        };

        var inactive = new List<string>();

        if (image is not null)
        {
            if (pass)
            {
                outputs["True"] = image;
                inactive.Add("False");
            }
            else
            {
                outputs["False"] = image;
                inactive.Add("True");
            }
        }
        else
        {
            // 没有图像时两个图像分支都不可用，下游图像节点会被跳过，
            // 但 Result/Message 仍然可以继续传递给后续文本/数值节点。
            inactive.Add("True");
            inactive.Add("False");
        }

        context.Report(1);

        var result = NodeResult.Ok(
            outputs,
            image,
            new Dictionary<string, double>
            {
                ["Result"] = pass ? 1 : 0
            });

        result.MarkInactive(inactive.ToArray());
        return Task.FromResult(result);
    }

    private static bool Evaluate(string op, string actual, string expected, bool hasImage)
    {
        var trimmedExpected = expected.Trim();

        switch (op)
        {
            case "为空":
                return string.IsNullOrWhiteSpace(actual);
            case "非空":
                return !string.IsNullOrWhiteSpace(actual);
            case "为真":
                return bool.TryParse(actual, out var isTrue) ? isTrue : false;
            case "为假":
                return bool.TryParse(actual, out var isFalse) ? !isFalse : false;
            case "有图像":
                return hasImage;
            case "包含":
                return actual.Contains(trimmedExpected, StringComparison.OrdinalIgnoreCase);
            case "不包含":
                return !actual.Contains(trimmedExpected, StringComparison.OrdinalIgnoreCase);
            case "开头是":
                return actual.StartsWith(trimmedExpected, StringComparison.OrdinalIgnoreCase);
            case "结尾是":
                return actual.EndsWith(trimmedExpected, StringComparison.OrdinalIgnoreCase);
            case "正则匹配":
                try
                {
                    return Regex.IsMatch(
                        actual,
                        string.IsNullOrEmpty(trimmedExpected) ? "^$" : trimmedExpected,
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                        TimeSpan.FromMilliseconds(250));
                }
                catch (ArgumentException)
                {
                    return false;
                }
        }

        var left = 0d;
        var right = 0d;
        var numeric = TryParseNumber(actual, out left) & TryParseNumber(trimmedExpected, out right);

        return op switch
        {
            "大于" => numeric ? left > right : string.Compare(actual, trimmedExpected, StringComparison.OrdinalIgnoreCase) > 0,
            "大于等于" => numeric ? left >= right : string.Compare(actual, trimmedExpected, StringComparison.OrdinalIgnoreCase) >= 0,
            "小于" => numeric ? left < right : string.Compare(actual, trimmedExpected, StringComparison.OrdinalIgnoreCase) < 0,
            "小于等于" => numeric ? left <= right : string.Compare(actual, trimmedExpected, StringComparison.OrdinalIgnoreCase) <= 0,
            "不等于" => numeric
                ? Math.Abs(left - right) > 1e-9
                : !string.Equals(actual, trimmedExpected, StringComparison.OrdinalIgnoreCase),
            _ => numeric
                ? Math.Abs(left - right) <= 1e-9
                : string.Equals(actual, trimmedExpected, StringComparison.OrdinalIgnoreCase)
        };
    }

    private static bool TryParseNumber(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string ToText(object? value)
    {
        if (value is null) return string.Empty;
        if (value is bool flag) return flag ? "true" : "false";
        if (value is IImagePayload) return "<image>";
        if (value is Mat) return "<image>";
        if (value is IFormattable formattable) return formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty;
        return value.ToString() ?? string.Empty;
    }

    private static string Describe(string text)
        => string.IsNullOrWhiteSpace(text) ? "“”" : $"“{text}”";

    private static object? Passthrough(object? value)
        => value is Mat mat ? new OpenCvImagePayload(mat) : value;
}
