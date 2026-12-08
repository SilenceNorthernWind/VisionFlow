using System.Globalization;
using System.IO;
using System.Windows;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Models;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

/// <summary>双击 3D 深度图节点或点击属性面板“3D 查看”时打开的深度图查看器入口。</summary>
public static class DepthViewerLauncher
{
    public static bool IsSupported(NodeViewModel node) => node.Type.Supports3DViewer;

    /// <summary>
    /// 打开 3D 查看器。优先使用节点上次运行输出的深度载荷，没有运行时回退到按参数读取文件。
    /// </summary>
    public static bool Edit(NodeViewModel node, Window? owner = null)
    {
        if (!IsSupported(node))
        {
            return false;
        }

        if (!TryResolveDepth(node, out var depth, out var message) || depth is null)
        {
            MessageBox.Show(owner ?? Application.Current?.MainWindow,
                message ?? "没有可显示的深度数据。请先选择深度图文件并运行一次节点。",
                "3D 深度图查看器",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return false;
        }

        var window = new DepthViewerWindow(depth, node.Name);
        if (owner is not null && !ReferenceEquals(owner, window))
        {
            window.Owner = owner;
        }

        window.ShowDialog();
        return true;
    }

    private static bool TryResolveDepth(NodeViewModel node, out IDepthPayload? depth, out string? message)
    {
        depth = null;
        message = null;

        foreach (var output in node.ResultOutputs)
        {
            if (output.RawValue is IDepthPayload payload)
            {
                depth = payload;
                return true;
            }
        }

        var path = ReadText(node, "FilePath");
        if (string.IsNullOrWhiteSpace(path))
        {
            message = "当前节点没有深度数据：请先在属性面板选择 16 位 TIF/PNG 深度图，或运行一次节点。";
            return false;
        }

        if (!DepthImage.TryLoad(path, out var snapshot, out var error) || snapshot is null)
        {
            message = error ?? $"读取深度图失败：{path}";
            return false;
        }

        depth = new DepthSnapshot(
            snapshot.Data,
            snapshot.Width,
            snapshot.Height,
            ReadDouble(node, "XResolution", 0.05),
            ReadDouble(node, "YResolution", 0.05),
            ReadDouble(node, "ZResolution", 0.005),
            Math.Clamp(ReadInt(node, "Datum", 32768), 0, 65535));
        return true;
    }

    private static string ReadText(NodeViewModel node, string key)
        => node.Parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase))?.Value
           ?? node.Model.GetParameter(key, string.Empty);

    private static int ReadInt(NodeViewModel node, string key, int fallback)
        => int.TryParse(ReadText(node, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    private static double ReadDouble(NodeViewModel node, string key, double fallback)
        => double.TryParse(ReadText(node, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
}
