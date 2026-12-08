using System.Globalization;
using System.Text;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 多条件判断：每行一条“字段 运算符 值”，按 AND / OR 组合后只激活一个图像分支。
/// 字段支持 A/B/C/D 四个输入端口，也支持 Image（判断是否有图像）。
/// </summary>
[AlgorithmNode("logic.multiCondition")]
public sealed class MultiConditionNode : AlgorithmNodeBase
{
    private const string DefaultConditions = """
A 大于 0
B 非空
""";

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.multiCondition",
        DisplayName = "多条件判断",
        Category = "逻辑",
        Description = "每行一条条件（如“A 大于 10”），支持 AND/OR 组合，命中后走 True 分支。",
        Icon = "FilterVariant",
        AccentColor = "#FFB74D",
        Inputs = new List<PortDefinition>
        {
            new("A", "值 A", "Any", true),
            new("B", "值 B", "Any", true),
            new("C", "值 C", "Any", true),
            new("D", "值 D", "Any", true),
            new("Image", "图像", "Image", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("True", "条件成立", "Image"),
            new("False", "条件不成立", "Image"),
            new("Result", "结果", "Text"),
            new("Message", "说明", "Text"),
            new("Details", "逐条结果", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Multiline("Conditions", "条件列表", DefaultConditions,
                "每行一条：字段 运算符 值。字段为 A/B/C/D/Image；运算符支持 > >= < <= == != 大于 小于 等于 包含 非空 为空 为真 为假 有图像。"),
            ParameterDefinition.Choice("Logic", "组合方式", new[] { "全部满足 (AND)", "任一满足 (OR)" }, "全部满足 (AND)"),
            ParameterDefinition.Boolean("IgnoreCase", "文本忽略大小写", true)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var text = context.Parameters.GetString("Conditions", DefaultConditions);
        var logic = context.Parameters.GetString("Logic", "全部满足 (AND)");
        var ignoreCase = context.Parameters.GetBool("IgnoreCase", true);

        var image = context.GetInput("Image") is Mat mat
            ? new OpenCvImagePayload(mat)
            : context.GetInput("Image") as IImagePayload;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["A"] = ToText(context.GetInput("A")),
            ["B"] = ToText(context.GetInput("B")),
            ["C"] = ToText(context.GetInput("C")),
            ["D"] = ToText(context.GetInput("D"))
        };

        var lines = (text ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal))
            .ToList();

        var details = new StringBuilder();
        var used = 0;
        var passed = 0;
        var allOk = true;
        var anyOk = false;

        foreach (var line in lines)
        {
            if (!TryParse(line, out var field, out var op, out var expected))
            {
                allOk = false;
                details.AppendLine($"× 无法解析：{line}");
                continue;
            }

            var isImage = string.Equals(field, "Image", StringComparison.OrdinalIgnoreCase);
            if (!isImage && !values.ContainsKey(field))
            {
                allOk = false;
                details.AppendLine($"× 未知字段 {field}（可用 A/B/C/D/Image）");
                continue;
            }

            var actual = isImage ? (image is not null ? "<image>" : string.Empty) : values[field];
            var ok = Evaluate(op, actual, expected, image is not null, ignoreCase);

            used++;
            if (ok)
            {
                passed++;
                anyOk = true;
            }
            else
            {
                allOk = false;
            }

            details.AppendLine($"{(ok ? "√" : "×")} {line}  （实际：{Describe(actual)}）");
        }

        if (used == 0)
        {
            // 没有有效条件时默认放行，避免流程被空配置卡住。
            allOk = true;
            anyOk = true;
            details.AppendLine("未配置有效条件，默认放行。");
        }

        var isAnd = !logic.Contains("OR", StringComparison.OrdinalIgnoreCase)
                    && !logic.Contains("任一", StringComparison.Ordinal);
        var result = isAnd ? allOk : anyOk;

        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Result"] = result ? "true" : "false",
            ["Message"] = $"多条件（{(isAnd ? "AND" : "OR")}）：{passed}/{used} 条成立 → {(result ? "命中" : "未命中")}",
            ["Details"] = details.ToString().TrimEnd()
        };

        var inactive = new List<string>();
        if (image is not null)
        {
            if (result)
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
            inactive.Add("True");
            inactive.Add("False");
        }

        context.Report(1);

        var nodeResult = NodeResult.Ok(
            outputs,
            image,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Passed"] = passed,
                ["Total"] = used,
                ["Result"] = result ? 1 : 0
            });

        nodeResult.MarkInactive(inactive.ToArray());
        return Task.FromResult(nodeResult);
    }

    private static bool TryParse(string line, out string field, out string op, out string expected)
    {
        field = string.Empty;
        op = string.Empty;
        expected = string.Empty;

        // 先按空白拆分，再把剩余部分当作比较值（允许值里带空格）。
        var parts = line.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        field = parts[0];
        var rest = parts.Length > 1 ? parts[1].Trim() : string.Empty;

        var operators = new[]
        {
            ">=", "<=", "==", "!=", ">", "<",
            "大于等于", "小于等于", "不等于", "大于", "小于", "等于",
            "包含", "不包含", "非空", "为空", "为真", "为假", "有图像"
        };

        foreach (var candidate in operators)
        {
            if (rest.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
            {
                op = candidate;
                expected = rest[candidate.Length..].Trim().Trim('"', '\'');
                return true;
            }
        }

        return false;
    }

    private static bool Evaluate(string op, string actual, string expected, bool hasImage, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trimmed = expected.Trim();

        switch (op)
        {
            case "为空":
                return string.IsNullOrWhiteSpace(actual) || actual == "<image>" && !hasImage;
            case "非空":
                return !string.IsNullOrWhiteSpace(actual) && !(actual == "<image>" && !hasImage);
            case "为真":
                return bool.TryParse(actual, out var truth) && truth;
            case "为假":
                return !bool.TryParse(actual, out var lie) || !lie;
            case "有图像":
                return hasImage;
            case "包含":
            case "不包含":
                var contains = actual.Contains(trimmed, comparison);
                return op == "包含" ? contains : !contains;
        }

        var numeric = TryParseNumber(actual, out var left) & TryParseNumber(trimmed, out var right);
        var textCompare = string.Compare(actual, trimmed, comparison);

        return op switch
        {
            ">" or "大于" => numeric ? left > right : textCompare > 0,
            ">=" or "大于等于" => numeric ? left >= right : textCompare >= 0,
            "<" or "小于" => numeric ? left < right : textCompare < 0,
            "<=" or "小于等于" => numeric ? left <= right : textCompare <= 0,
            "!=" or "不等于" => numeric ? Math.Abs(left - right) > 1e-9 : textCompare != 0,
            _ => numeric ? Math.Abs(left - right) <= 1e-9 : textCompare == 0
        };
    }

    private static bool TryParseNumber(string value, out double number)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
           || double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out number);

    private static string ToText(object? value)
    {
        if (value is null) return string.Empty;
        if (value is bool flag) return flag ? "true" : "false";
        if (value is IImagePayload) return "<image>";
        if (value is Mat) return "<image>";
        if (value is IFormattable formattable) return formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty;
        return value.ToString() ?? string.Empty;
    }

    private static string Describe(string value)
        => string.IsNullOrWhiteSpace(value) ? "空" : $"“{value}”";
}
