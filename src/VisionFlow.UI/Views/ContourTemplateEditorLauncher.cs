using System.Windows;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

/// <summary>双击模板节点或点击属性面板“学习模板”时打开的通用模板学习窗口。</summary>
public static class ContourTemplateEditorLauncher
{
    public static bool IsSupported(NodeViewModel node) => node.Type.SupportsTemplate;

    public static bool Edit(NodeViewModel node, Window? owner = null)
    {
        if (!IsSupported(node))
        {
            return false;
        }

        var window = new ContourTemplateEditorWindow(node);
        if (owner is not null && !ReferenceEquals(owner, window))
        {
            window.Owner = owner;
        }

        window.ShowDialog();
        return true;
    }
}
