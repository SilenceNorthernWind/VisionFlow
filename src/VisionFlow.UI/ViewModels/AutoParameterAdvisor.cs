using System.Globalization;
using VisionFlow.Core.Models;

namespace VisionFlow.UI.ViewModels;

/// <summary>
/// 连线后的自动参数调整：把明显不合法或默认值不合适的参数收紧，减少手动调参。
/// 只修改仍为默认值、且能确定安全的参数，用户手动改过的值不会被覆盖。
/// </summary>
public static class AutoParameterAdvisor
{
    private static readonly HashSet<string> OddKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Kernel", "OpenKernel", "BlockSize", "KSize", "BlurSize", "CannyKernel",
        "MorphKernel", "ApertureSize", "GaussianKernel", "ErodeKernel", "DilateKernel"
    };

    /// <summary>
    /// 对目标节点应用一次自动调整，返回实际改动的参数个数。
    /// sourceNode 用于按上游分辨率推导面积类阈值（例如 MinArea）。
    /// </summary>
    public static int Apply(NodeViewModel target, NodeViewModel? sourceNode)
    {
        var changes = 0;

        foreach (var parameter in target.Parameters)
        {
            if (!parameter.Kind.Equals(ParameterKind.Number)
                && !parameter.Kind.Equals(ParameterKind.Integer))
            {
                continue;
            }

            if (!TryParse(parameter.Value, out var value))
            {
                continue;
            }

            var adjusted = value;
            var definition = parameter.Descriptor;

            if (OddKeys.Contains(parameter.Key))
            {
                var rounded = Math.Round(adjusted);
                if (rounded < 1) rounded = 1;
                if ((int)rounded % 2 == 0) rounded += 1;
                adjusted = rounded;
            }

            if (definition.Min.HasValue && adjusted < definition.Min.Value)
            {
                adjusted = definition.Min.Value;
            }

            if (definition.Max.HasValue && adjusted > definition.Max.Value)
            {
                adjusted = definition.Max.Value;
            }

            if (string.Equals(parameter.Key, "MinScore", StringComparison.OrdinalIgnoreCase))
            {
                adjusted = Math.Clamp(adjusted, 0, 1);
            }

            if (Math.Abs(adjusted - value) < 0.000001)
            {
                continue;
            }

            parameter.NumericValue = adjusted;
            changes++;
        }

        changes += ApplyResolutionHeuristic(target, sourceNode);
        return changes;
    }

    /// <summary>
    /// 上游是固定分辨率图像源（相机/图像文件）时，按面积比例给出一个更合理的 MinArea 默认值，
    /// 仅当目标节点的 MinArea 仍是描述符默认值时生效。
    /// </summary>
    private static int ApplyResolutionHeuristic(NodeViewModel target, NodeViewModel? sourceNode)
    {
        if (sourceNode is null)
        {
            return 0;
        }

        var minArea = target.Parameters.FirstOrDefault(p =>
            string.Equals(p.Key, "MinArea", StringComparison.OrdinalIgnoreCase));
        if (minArea is null || !IsStillDefault(minArea))
        {
            return 0;
        }

        var width = ReadSourceDimension(sourceNode, "Width", "ImageWidth", "CaptureWidth");
        var height = ReadSourceDimension(sourceNode, "Height", "ImageHeight", "CaptureHeight");
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        // 约万分之五的画面面积：既能过滤噪点，又不会吞掉正常目标。
        var suggested = Math.Max(16, Math.Round(width * height * 0.0005));
        var definition = minArea.Descriptor;
        if (definition.Min.HasValue) suggested = Math.Max(definition.Min.Value, suggested);
        if (definition.Max.HasValue) suggested = Math.Min(definition.Max.Value, suggested);

        if (!TryParse(minArea.Value, out var current) || Math.Abs(current - suggested) < 0.5)
        {
            return 0;
        }

        minArea.NumericValue = suggested;
        return 1;
    }

    private static bool IsStillDefault(ParameterViewModel parameter)
        => string.Equals(parameter.Value, parameter.Descriptor.DefaultValue, StringComparison.Ordinal);

    private static double ReadSourceDimension(NodeViewModel node, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!node.Model.Parameters.TryGetValue(key, out var raw)) continue;
            if (TryParse(raw, out var value) && value > 0)
            {
                return value;
            }
        }

        return 0;
    }

    private static bool TryParse(string? text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
