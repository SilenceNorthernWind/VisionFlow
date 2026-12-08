using Prism.Mvvm;
using VisionFlow.UI.Localization;

namespace VisionFlow.UI.ViewModels;

/// <summary>左侧导航项。标题/副标题按资源键实时读取，支持运行时切换语言。</summary>
public sealed class NavItem : BindableBase
{
    public NavItem(string key, string icon, object view)
    {
        Key = key;
        Icon = icon;
        View = view;
    }

    /// <summary>资源键前缀，例如 nav.editor → nav.editor.title / nav.editor.subtitle。</summary>
    public string Key { get; }

    public string Title => Loc.T($"{Key}.title");

    public string Subtitle => Loc.T($"{Key}.subtitle");

    public string Icon { get; }

    public object View { get; }

    /// <summary>语言切换后刷新标题绑定。</summary>
    public void Refresh()
    {
        RaisePropertyChanged(nameof(Title));
        RaisePropertyChanged(nameof(Subtitle));
    }
}
