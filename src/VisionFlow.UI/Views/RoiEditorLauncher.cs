using System.Globalization;
using System.Windows;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

/// <summary>双击节点或属性面板按钮共用的 ROI 编辑器入口。</summary>
public static class RoiEditorLauncher
{
    /// <summary>ROI 编辑器适用的节点类别；脚本、采集、逻辑、数据、IO 节点不参与。</summary>
    private static readonly HashSet<string> ExcludedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "脚本", "采集", "逻辑", "数据", "IO"
    };

    public static bool IsSupported(NodeViewModel node)
    {
        if (!node.Type.SupportsRoi)
        {
            return false;
        }

        return !ExcludedCategories.Contains(node.Type.Category);
    }

    /// <summary>打开 ROI 编辑器；用户确认后把形状与坐标写回节点参数。</summary>
    public static bool Edit(NodeViewModel node, Window? owner, PoseOffset? previewPose = null)
    {
        if (!IsSupported(node))
        {
            return false;
        }

        var image = node.OriginalBitmap ?? node.PreviewBitmap;
        var enabled = string.Equals(ReadText(node, RoiSupport.EnabledKey), "true", StringComparison.OrdinalIgnoreCase);

        var dialog = new RoiEditorWindow(
            image,
            ReadInt(node, RoiSupport.XKey),
            ReadInt(node, RoiSupport.YKey),
            ReadInt(node, RoiSupport.WidthKey),
            ReadInt(node, RoiSupport.HeightKey),
            enabled,
            ReadText(node, RoiSupport.ShapeKey),
            ReadText(node, RoiSupport.PointsKey),
            ReadInt(node, RoiSupport.CenterXKey),
            ReadInt(node, RoiSupport.CenterYKey),
            ReadInt(node, RoiSupport.RadiusKey),
            previewPose,
            bool.TryParse(ReadText(node, RoiSupport.InheritPoseKey), out var followPose) ? followPose : true);

        if (owner is not null && !ReferenceEquals(owner, dialog))
        {
            dialog.Owner = owner;
        }

        if (dialog.ShowDialog() != true)
        {
            return false;
        }

        Write(node, RoiSupport.EnabledKey, dialog.RoiEnabled ? "true" : "false");
        Write(node, RoiSupport.ShapeKey, dialog.RoiShapeText);
        Write(node, RoiSupport.XKey, dialog.RoiX.ToString(CultureInfo.InvariantCulture));
        Write(node, RoiSupport.YKey, dialog.RoiY.ToString(CultureInfo.InvariantCulture));
        Write(node, RoiSupport.WidthKey, dialog.RoiWidth.ToString(CultureInfo.InvariantCulture));
        Write(node, RoiSupport.HeightKey, dialog.RoiHeight.ToString(CultureInfo.InvariantCulture));
        Write(node, RoiSupport.PointsKey, dialog.RoiPointsText);
        Write(node, RoiSupport.CenterXKey, dialog.RoiCenterX.ToString(CultureInfo.InvariantCulture));
        Write(node, RoiSupport.CenterYKey, dialog.RoiCenterY.ToString(CultureInfo.InvariantCulture));
        Write(node, RoiSupport.RadiusKey, dialog.RoiRadius.ToString(CultureInfo.InvariantCulture));
        Write(node, RoiSupport.InheritPoseKey, dialog.FollowPositionCorrection ? "true" : "false");

        node.NotifyChanged();
        return true;
    }

    private static string ReadText(NodeViewModel node, string key)
        => node.Parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase))?.Value
           ?? node.Model.GetParameter(key, string.Empty);

    private static int ReadInt(NodeViewModel node, string key)
        => int.TryParse(ReadText(node, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;

    private static void Write(NodeViewModel node, string key, string value)
    {
        var parameter = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (parameter is not null)
        {
            parameter.Value = value;
        }
        else
        {
            node.Model.Parameters[key] = value;
        }
    }
}
