using System.Globalization;
using System.Text.Json;
using VisionFlow.Core.Models;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Hmi;

/// <summary>属性面板下拉项：Key 写入模型，Title 显示中文。</summary>
public sealed record HmiChoice(string Key, string Title)
{
    public override string ToString() => Title;
}

/// <summary>绑定下拉项的固定集合。</summary>
public static class HmiChoices
{
    public static IReadOnlyList<HmiChoice> Directions { get; } = new[]
    {
        new HmiChoice(nameof(HmiBindingDirection.Display), "显示（读结果）"),
        new HmiChoice(nameof(HmiBindingDirection.Input), "输入（写参数）"),
        new HmiChoice(nameof(HmiBindingDirection.Command), "命令（触发运行）")
    };

    public static IReadOnlyList<HmiChoice> Sources { get; } = new[]
    {
        new HmiChoice(nameof(HmiBindingSource.OutputPort), "输出端口"),
        new HmiChoice(nameof(HmiBindingSource.Parameter), "节点参数"),
        new HmiChoice(nameof(HmiBindingSource.Metric), "运行指标"),
        new HmiChoice(nameof(HmiBindingSource.Preview), "预览图像"),
        new HmiChoice(nameof(HmiBindingSource.Status), "节点状态")
    };

    public static IReadOnlyList<HmiChoice> Converters { get; } = new[]
    {
        new HmiChoice(nameof(HmiValueConverterKind.Raw), "原始值"),
        new HmiChoice(nameof(HmiValueConverterKind.Number), "数值"),
        new HmiChoice(nameof(HmiValueConverterKind.Integer), "整数"),
        new HmiChoice(nameof(HmiValueConverterKind.Percent), "百分比"),
        new HmiChoice(nameof(HmiValueConverterKind.BooleanText), "OK / NG"),
        new HmiChoice(nameof(HmiValueConverterKind.Milliseconds), "毫秒")
    };

    public static IReadOnlyList<HmiChoice> TriggerScopes { get; } = new[]
    {
        new HmiChoice(nameof(HmiTriggerScope.Workflow), "运行整个流程"),
        new HmiChoice(nameof(HmiTriggerScope.Node), "运行到绑定节点")
    };

    public static string Title(IReadOnlyList<HmiChoice> choices, string? key)
        => choices.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase))?.Title ?? key ?? string.Empty;
}

/// <summary>
/// HMI 运行时的值转换：把节点输出、参数、指标、布尔状态统一转成显示文本 / 数值，
/// 也负责把输入控件的文本按参数类型规范化后写回节点。
/// </summary>
public static class HmiDataConverter
{
    public static string Format(object? value, HmiValueConverterKind converter, int digits, string prefix, string suffix)
    {
        var body = converter switch
        {
            HmiValueConverterKind.BooleanText => ToBoolean(value) ? "OK" : "NG",
            HmiValueConverterKind.Milliseconds => $"{ToDouble(value):0} ms",
            HmiValueConverterKind.Percent => $"{ToDouble(value):0.#} %",
            HmiValueConverterKind.Integer => $"{ToDouble(value):0}",
            HmiValueConverterKind.Number => $"{ToDouble(value).ToString("F" + Math.Clamp(digits, 0, 6), CultureInfo.InvariantCulture)}",
            _ => FormatRaw(value)
        };

        return string.Concat(prefix, body, suffix);
    }

    public static string FormatRaw(object? value)
    {
        switch (value)
        {
            case null:
                return string.Empty;
            case string text:
                return text;
            case bool flag:
                return flag ? "true" : "false";
            case double number:
                return number.ToString("0.###", CultureInfo.InvariantCulture);
            case float number:
                return number.ToString("0.###", CultureInfo.InvariantCulture);
            case decimal number:
                return number.ToString("0.###", CultureInfo.InvariantCulture);
            case int or long or short or byte:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            case DateTimeOffset time:
                return time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            case IFormattable formattable:
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            default:
                return value.ToString() ?? string.Empty;
        }
    }

    public static double ToDouble(object? value)
    {
        switch (value)
        {
            case null:
                return 0;
            case double d:
                return d;
            case float f:
                return f;
            case decimal m:
                return (double)m;
            case int i:
                return i;
            case long l:
                return l;
            case bool flag:
                return flag ? 1 : 0;
            case string text:
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0;
            case JsonElement element:
                return element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var number) ? number : 0;
            default:
                return double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var fallback)
                    ? fallback
                    : 0;
        }
    }

    public static bool ToBoolean(object? value)
    {
        switch (value)
        {
            case null:
                return false;
            case bool flag:
                return flag;
            case string text:
                if (bool.TryParse(text, out var parsed)) return parsed;
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    return Math.Abs(number) > 1e-9;
                }

                return !string.IsNullOrWhiteSpace(text)
                       && !string.Equals(text, "NG", StringComparison.OrdinalIgnoreCase)
                       && !string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)
                       && !string.Equals(text, "0", StringComparison.Ordinal);
            default:
                return Math.Abs(ToDouble(value)) > 1e-9;
        }
    }

    /// <summary>按节点参数的声明类型规范化输入文本，避免把“12abc”写进数值参数。</summary>
    public static string NormalizeParameterText(NodeViewModel node, string key, string? text)
    {
        var definition = node.Type.Parameters.FirstOrDefault(p =>
            string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

        var raw = (text ?? string.Empty).Trim();
        if (definition is null)
        {
            return raw;
        }

        switch (definition.Kind)
        {
            case ParameterKind.Number:
            {
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    number = 0;
                }

                if (definition.Min.HasValue) number = Math.Max(definition.Min.Value, number);
                if (definition.Max.HasValue) number = Math.Min(definition.Max.Value, number);
                return number.ToString("0.######", CultureInfo.InvariantCulture);
            }
            case ParameterKind.Integer:
            {
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    number = 0;
                }

                var value = (int)Math.Round(number, MidpointRounding.AwayFromZero);
                if (definition.Min.HasValue) value = Math.Max((int)definition.Min.Value, value);
                if (definition.Max.HasValue) value = Math.Min((int)definition.Max.Value, value);
                return value.ToString(CultureInfo.InvariantCulture);
            }
            case ParameterKind.Boolean:
                return ToBoolean(raw) ? "true" : "false";
            default:
                return raw;
        }
    }

    /// <summary>把参数的当前字符串值转成数值（滑块 / 进度条初始化用）。</summary>
    public static double ParameterNumber(NodeViewModel? node, string key, double fallback)
    {
        if (node is null || string.IsNullOrWhiteSpace(key))
        {
            return fallback;
        }

        return double.TryParse(node.Model.GetParameter(key, string.Empty),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
    }
}

/// <summary>绑定键候选：端口、参数、指标。属性面板与绑定管理共用。</summary>
public static class HmiBindingCatalog
{
    public static IReadOnlyList<HmiChoice> KeysFor(NodeViewModel? node, HmiBindingSource source)
    {
        if (node is null)
        {
            return Array.Empty<HmiChoice>();
        }

        switch (source)
        {
            case HmiBindingSource.OutputPort:
                return node.Type.Outputs
                    .Where(p => !p.Hidden)
                    .Select(p => new HmiChoice(p.Name, $"{p.DisplayName} ({p.Name})"))
                    .ToList();
            case HmiBindingSource.Parameter:
                return node.Type.Parameters
                    .Where(p => !p.Hidden)
                    .Select(p => new HmiChoice(p.Key, $"{p.DisplayName} ({p.Key})"))
                    .ToList();
            case HmiBindingSource.Metric:
                return node.Metrics
                    .Select(m => new HmiChoice(m.Name, m.Name))
                    .GroupBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();
            default:
                return Array.Empty<HmiChoice>();
        }
    }

    /// <summary>绑定是否缺少必要目标（命令控件只要求节点，可留空表示整个流程）。</summary>
    public static bool IsIncomplete(HmiBinding binding, HmiControlKind kind)
    {
        if (binding.Direction == HmiBindingDirection.Command)
        {
            return binding.TriggerScope == HmiTriggerScope.Node && string.IsNullOrWhiteSpace(binding.NodeId);
        }

        if (string.IsNullOrWhiteSpace(binding.NodeId))
        {
            return true;
        }

        // 输出端口留空表示整个输出字典（表格），是合法绑定。
        if (binding.Source == HmiBindingSource.OutputPort)
        {
            return false;
        }

        return binding.Source is HmiBindingSource.Parameter or HmiBindingSource.Metric
               && string.IsNullOrWhiteSpace(binding.Key);
    }
}