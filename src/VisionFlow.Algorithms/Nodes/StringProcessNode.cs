using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 字符串处理：拼接、格式化、替换、截取、正则提取与大小写转换。
/// 常配合条件判断实现“字符分支”（例如条码前缀判断、OCR 关键字匹配）。
/// </summary>
[AlgorithmNode("logic.string")]
public sealed class StringProcessNode : AlgorithmNodeBase
{
    private static readonly string[] Modes =
    {
        "拼接", "格式化", "替换", "截取", "正则提取", "大小写", "去空格"
    };

    private static readonly string[] Cases = { "大写", "小写", "首字母大写" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.string",
        DisplayName = "字符串处理",
        Category = "数据",
        Description = "对文本做拼接、格式化、替换、截取或正则提取，输出结果供条件判断与通信使用。",
        Icon = "FormatText",
        AccentColor = "#42A5F5",
        Inputs = new List<PortDefinition>
        {
            new("A", "文本A", "Text", true),
            new("B", "文本B", "Text", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Text", "结果文本", "Text"),
            new("Length", "长度", "Number"),
            new("MatchCount", "匹配数", "Number"),
            new("Message", "说明", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "处理方式", Modes, "拼接"),
            ParameterDefinition.Text("Separator", "拼接分隔符", "", "拼接模式下放在 A 与 B 之间"),
            ParameterDefinition.Text("Template", "格式模板", "{0}-{1}", "格式化模式：{0}=文本A，{1}=文本B"),
            ParameterDefinition.Text("Old", "查找", "", "替换模式下使用"),
            ParameterDefinition.Text("New", "替换为", "", "替换模式下使用"),
            ParameterDefinition.Integer("Start", "起始位置", 0, -100_000, 100_000, 1, null, "截取模式；负数表示从末尾倒数"),
            ParameterDefinition.Integer("Length", "长度", 0, 0, 100_000, 1, null, "截取模式；0 表示到末尾"),
            ParameterDefinition.Text("Pattern", "正则表达式", @"[\w-]+", "正则提取模式使用"),
            ParameterDefinition.Text("Group", "提取分组", "0", "分组序号或命名分组"),
            ParameterDefinition.Boolean("IgnoreCase", "忽略大小写", true),
            ParameterDefinition.Choice("Case", "大小写", Cases, "大写")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var mode = context.Parameters.GetString("Mode", "拼接");
        var a = ToText(context.GetInput("A"));
        var b = ToText(context.GetInput("B"));
        var options = context.Parameters.GetBool("IgnoreCase", true)
            ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
            : RegexOptions.CultureInvariant;

        var matchCount = 0;
        string text;

        try
        {
            switch (mode)
            {
                case "格式化":
                    text = Format(context.Parameters.GetString("Template", "{0}-{1}"), a, b);
                    break;
                case "替换":
                    text = Replace(a, context.Parameters.GetString("Old", string.Empty), context.Parameters.GetString("New", string.Empty), options);
                    break;
                case "截取":
                    text = Substring(a, context.Parameters.GetInt("Start", 0), context.Parameters.GetInt("Length", 0));
                    break;
                case "正则提取":
                    var matches = Regex.Matches(a, context.Parameters.GetString("Pattern", @"[\w-]+"), options);
                    matchCount = matches.Count;
                    text = Extract(matches, context.Parameters.GetString("Group", "0"));
                    break;
                case "大小写":
                    text = context.Parameters.GetString("Case", "大写") switch
                    {
                        "小写" => a.ToLowerInvariant(),
                        "首字母大写" => ToTitleCase(a),
                        _ => a.ToUpperInvariant()
                    };
                    break;
                case "去空格":
                    text = new string(a.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
                    break;
                default:
                    text = a + context.Parameters.GetString("Separator", string.Empty) + b;
                    break;
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult(NodeResult.Failure($"字符串处理失败：{ex.Message}", ex.ToString()));
        }

        var message = $"{mode}：{Describe(a)} → {Describe(text)}";

        context.Report(1);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Text"] = text,
                ["Length"] = (double)text.Length,
                ["MatchCount"] = (double)matchCount,
                ["Message"] = message
            },
            null,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Length"] = text.Length,
                ["MatchCount"] = matchCount
            }));
    }

    private static string Format(string template, string a, string b)
        => (template ?? string.Empty)
            .Replace("{0}", a, StringComparison.Ordinal)
            .Replace("{1}", b, StringComparison.Ordinal);

    private static string Replace(string source, string oldValue, string newValue, RegexOptions options)
    {
        if (string.IsNullOrEmpty(oldValue))
        {
            return source;
        }

        return Regex.Replace(source, Regex.Escape(oldValue), _ => newValue, options);
    }

    private static string Substring(string source, int start, int length)
    {
        if (string.IsNullOrEmpty(source))
        {
            return string.Empty;
        }

        var offset = start < 0 ? source.Length + start : start;
        offset = Math.Clamp(offset, 0, source.Length);

        if (length <= 0)
        {
            return source[offset..];
        }

        var count = Math.Min(length, source.Length - offset);
        return count <= 0 ? string.Empty : source.Substring(offset, count);
    }

    private static string Extract(MatchCollection matches, string group)
    {
        if (matches.Count == 0)
        {
            return string.Empty;
        }

        var match = matches[0];
        var key = group?.Trim() ?? "0";

        if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
        {
            return index >= 0 && index < match.Groups.Count ? match.Groups[index].Value : string.Empty;
        }

        return match.Groups[key].Success ? match.Groups[key].Value : string.Empty;
    }

    private static string ToTitleCase(string text)
        => text.Length <= 1
            ? text.ToUpperInvariant()
            : char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant();

    private static string ToText(object? value)
    {
        switch (value)
        {
            case null:
                return string.Empty;
            case string text:
                return text;
            case bool flag:
                return flag ? "true" : "false";
            case IImagePayload image:
                return $"<image {image.Width}x{image.Height}>";
            case byte[] bytes:
                return Encoding.UTF8.GetString(bytes);
            case IFormattable formattable:
                return formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty;
            default:
                return value.ToString() ?? string.Empty;
        }
    }

    private static string Describe(string text)
        => string.IsNullOrEmpty(text) ? "“”" : $"“{text}”";
}