using System.Collections;
using System.Globalization;
using System.Text.Json;
using VisionFlow.Core.Models;

namespace VisionFlow.UI.ViewModels;

/// <summary>运行结果面板中的一行：输出端口、数据类型与格式化后的值。</summary>
public sealed class OutputItem
{
    public OutputItem(string port, object? value)
    {
        Port = port;
        RawValue = value;
        Value = Format(value);
        TypeName = DescribeType(value);
        Display = $"{Port} = {Value}";
        CopyCommand = new Prism.Commands.DelegateCommand(() => CopyToClipboard(Display));
    }

    public object? RawValue { get; }

    public string Port { get; }

    public string Value { get; }

    public string TypeName { get; }

    public string Display { get; }

    /// <summary>复制“端口 = 值”这一行。</summary>
    public Prism.Commands.DelegateCommand CopyCommand { get; }

    private static void CopyToClipboard(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(text);
        }
        catch
        {
            // 剪贴板被占用时忽略。
        }
    }

    /// <summary>取输出对象中便于在监控卡片展示的纯文本结果。</summary>
    public static string? ExtractText(IReadOnlyDictionary<string, object?> outputs)
    {
        foreach (var pair in outputs)
        {
            if (pair.Value is string text && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        foreach (var key in new[] { "Text", "Result", "Message", "Value" })
        {
            if (outputs.TryGetValue(key, out var value) && value is not null)
            {
                var formatted = Format(value);
                if (!string.IsNullOrWhiteSpace(formatted)) return formatted;
            }
        }

        return null;
    }

    public static string Format(object? value)
    {
        switch (value)
        {
            case null:
                return "—";
            case string text:
                return text;
            case bool flag:
                return flag ? "True" : "False";
            case IImagePayload image:
                return $"图像 {image.Width}×{image.Height}×{image.Channels}";
            case NodeData data:
                return data.ToString();
            case PointData point:
                return point.ToString();
            case double number:
                return number.ToString("0.###", CultureInfo.InvariantCulture);
            case float single:
                return single.ToString("0.###", CultureInfo.InvariantCulture);
            case decimal dec:
                return dec.ToString("0.###", CultureInfo.InvariantCulture);
            case Enum enumValue:
                return enumValue.ToString();
            case JsonElement element:
                return element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.ToString();
            case IDictionary dictionary:
                return string.Join(", ", dictionary.Keys.Cast<object>()
                    .Select(key => $"{key}={Format(dictionary[key])}"));
            case IEnumerable enumerable:
                return string.Join(", ", enumerable.Cast<object?>().Select(Format));
            default:
                return value.ToString() ?? value.GetType().Name;
        }
    }

    private static string DescribeType(object? value) => value switch
    {
        null => "null",
        IImagePayload => "Image",
        NodeData data => data.DataType,
        PointData => "Point",
        string => "string",
        bool => "bool",
        double or float or decimal or int or long => "number",
        _ => value.GetType().Name
    };
}
