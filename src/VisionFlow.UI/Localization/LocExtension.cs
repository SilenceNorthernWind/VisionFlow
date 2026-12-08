using System.Windows.Data;
using System.Windows.Markup;
using VisionFlow.UI.Services;

namespace VisionFlow.UI.Localization;

/// <summary>
/// XAML 多语言标记扩展：{loc:Loc canvas.title}。
/// 绑定到 LocalizationService 索引器，语言切换时自动刷新，无需重建界面。
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]")
        {
            Source = LocalizationService.Instance,
            Mode = BindingMode.OneWay
        };

        return binding.ProvideValue(serviceProvider);
    }
}

/// <summary>代码中读取多语言文本的快捷入口。</summary>
public static class Loc
{
    public static string T(string key) => LocalizationService.Instance[key];

    public static string T(string key, params object?[] args)
    {
        var template = LocalizationService.Instance[key];
        try
        {
            return string.Format(template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }
}
