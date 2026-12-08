using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 3D 深度图（TIF）：读取 16 位单通道 TIF/PNG 点激光轮廓，输出深度载荷与伪彩预览。
/// 双击节点可打开 3D 查看器查看点云/网格与深度融合图（对齐 via-visual3dtool）。
/// </summary>
[AlgorithmNode("image.depth")]
public sealed class DepthImageNode : AlgorithmNodeBase
{
    /// <summary>深度节点输出的数据类型标记，UI 用它判断能否打开 3D 查看器。</summary>
    public const string DepthDataType = "Depth";

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.depth",
        DisplayName = "3D 深度图",
        Category = "采集",
        Description = "读取 16 位深度 TIF/PNG，输出深度数据；双击节点查看 3D 点云与深度融合图。",
        Icon = "ChartScatterPlotHexbin",
        AccentColor = "#7E57C2",
        Supports3DViewer = true,
        Inputs = new List<PortDefinition>(),
        Outputs = new List<PortDefinition>
        {
            new("Depth", "深度图", DepthDataType),
            new("Image", "伪彩预览", "Image")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.File("FilePath", "深度图路径"),
            ParameterDefinition.Number("XResolution", "X 分辨率", 0.05, 0.0001, 1000, 0.001, "mm/px"),
            ParameterDefinition.Number("YResolution", "Y 分辨率", 0.05, 0.0001, 1000, 0.001, "mm/px"),
            ParameterDefinition.Number("ZResolution", "Z 分辨率", 0.005, 0.00001, 100, 0.0001, "mm/级"),
            ParameterDefinition.Integer("Datum", "零高度基准", 32768, 0, 65535, 1,
                description: "深度值为该值时高度视为 0，点激光常见取值 32768"),
            ParameterDefinition.Choice("Segmentation", "主区域分割", new[] { "Off", "On" }, "Off",
                "按直方图主峰裁剪，过滤掉背景与离群高度"),
            ParameterDefinition.Integer("Step", "点云降采样", 3, 1, 16, 1,
                description: "点云与网格按该步长抽样，1 为全分辨率（较慢）"),
            ParameterDefinition.Choice("PreviewMode", "预览方式", new[] { "PseudoColor", "Gray", "Shaded" }, "PseudoColor")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        context.Report(0.05);

        var path = context.Parameters.GetString("FilePath");
        if (string.IsNullOrWhiteSpace(path))
        {
            return Task.FromResult(Fail("未配置深度图路径：请在属性面板选择 16 位 TIF/PNG 文件"));
        }

        if (!DepthImage.TryLoad(path, out var snapshot, out var error) || snapshot is null)
        {
            return Task.FromResult(Fail(error ?? $"读取深度图失败：{path}"));
        }

        context.Report(0.4);

        var xResolution = Math.Max(0.0001, context.Parameters.GetDouble("XResolution", 0.05));
        var yResolution = Math.Max(0.0001, context.Parameters.GetDouble("YResolution", 0.05));
        var zResolution = Math.Max(0.00001, context.Parameters.GetDouble("ZResolution", 0.005));
        var datum = Math.Clamp(context.Parameters.GetInt("Datum", 32768), 0, 65535);

        var source = new DepthSnapshot(snapshot.Data, snapshot.Width, snapshot.Height,
            xResolution, yResolution, zResolution, datum);

        var segmented = string.Equals(context.Parameters.GetString("Segmentation", "Off"), "On", StringComparison.OrdinalIgnoreCase)
            ? DepthImage.SegmentMainRegion(source)
            : source;

        context.Report(0.7);

        var statistics = DepthImage.GetStatistics(segmented);
        var previewImage = BuildPreview(segmented, context.Parameters.GetString("PreviewMode", "PseudoColor"),
            (ushort)Math.Clamp(statistics.Min, 0, 65535), (ushort)Math.Clamp(statistics.Max, 0, 65535));

        context.Report(0.95);

        var outputs = new Dictionary<string, object?>
        {
            ["Depth"] = segmented,
            ["Image"] = Wrap(previewImage)
        };

        var metrics = new Dictionary<string, double>
        {
            ["Width"] = segmented.Width,
            ["Height"] = segmented.Height,
            ["MinGray"] = statistics.Min,
            ["MaxGray"] = statistics.Max,
            ["MeanGray"] = Math.Round(statistics.Mean, 2),
            ["ValidPixels"] = statistics.Valid,
            ["ZeroPixels"] = statistics.Zero,
            ["HeightRange"] = Math.Round((statistics.Max - statistics.Min) * zResolution, 4)
        };

        return Task.FromResult(NodeResult.Ok(outputs, Wrap(previewImage.Clone()), metrics));
    }

    private static Mat BuildPreview(DepthSnapshot depth, string mode, ushort lowGray, ushort highGray)
    {
        if (lowGray >= highGray)
        {
            highGray = (ushort)Math.Min(65535, lowGray + 1);
        }

        var width = depth.Width;
        var height = depth.Height;
        var low = lowGray;
        var high = highGray;

        if (string.Equals(mode, "Gray", StringComparison.OrdinalIgnoreCase))
        {
            var gray = DepthImage.ToGrayBytes(depth, low, high);
            return new Mat(height, width, MatType.CV_8UC1, gray);
        }

        if (string.Equals(mode, "Shaded", StringComparison.OrdinalIgnoreCase))
        {
            var shaded = DepthImage.ToShadedBytes(depth, low, high);
            return new Mat(height, width, MatType.CV_8UC1, shaded);
        }

        var color = DepthImage.ToPseudoColorBytes(depth, low, high);
        return new Mat(height, width, MatType.CV_8UC3, color);
    }
}
