using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>颜色识别：统计最大目标区域的平均 BGR 颜色。</summary>
[AlgorithmNode("vision.color")]
public sealed class ColorIdentifyNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.color",
        DisplayName = "颜色识别",
        Category = "识别",
        Description = "取最大轮廓区域的平均颜色，输出十六进制色值与亮度。",
        Icon = "PaletteOutline",
        AccentColor = "#EC407A",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "彩色图", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("ColorData", "颜色对象", "ColorData"),
            new("Color", "颜色", "Text"),
            new("Brightness", "亮度", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Number("MinArea", "最小面积", 300, 0, 10_000_000, 10, "px²")
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var color = EnsureBgr(roi.Image);
        using var gray = EnsureGray(color);
        var minArea = context.Parameters.GetDouble("MinArea", 300);

        context.Report(0.3);
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var largest = contours
            .Select(c => (Contour: c, Area: Cv2.ContourArea(c)))
            .Where(x => x.Area >= minArea)
            .OrderByDescending(x => x.Area)
            .FirstOrDefault();

        Scalar mean;
        string regionText;

        if (largest.Contour is null)
        {
            mean = Cv2.Mean(color);
            // OpenCV 的 Hershey 字体不支持中文，使用 ASCII 避免显示为“???”。
            regionText = "Full";
        }
        else
        {
            using var mask = new Mat(color.Size(), MatType.CV_8UC1, Scalar.Black);
            Cv2.DrawContours(mask, new[] { largest.Contour }, -1, Scalar.White, -1);
            mean = Cv2.Mean(color, mask);
            regionText = "Target";
        }

        var hex = ToHex(mean);
        var brightness = 0.114 * mean.Val0 + 0.587 * mean.Val1 + 0.299 * mean.Val2;
        var annotated = color.Clone();
        Cv2.Rectangle(annotated, new Rect(12, 12, 180, 56), new Scalar(30, 30, 30), -1);
        Cv2.PutText(annotated, $"{hex}  {regionText}", new Point(20, 46),
            HersheyFonts.HersheyPlain, 0.9, new Scalar(240, 240, 240), 1, LineTypes.AntiAlias);

        var payload = Wrap(annotated);
        var colorData = new ColorData
        {
            Hex = hex,
            B = mean.Val0,
            G = mean.Val1,
            R = mean.Val2,
            Brightness = brightness,
            Region = regionText,
            Area = largest.Contour is null ? color.Width * color.Height : largest.Area,
            SourceNodeId = context.Node.Id,
            SourceNodeName = context.Node.Name
        };
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["B"] = mean.Val0,
            ["G"] = mean.Val1,
            ["R"] = mean.Val2,
            ["Brightness"] = brightness
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["ColorData"] = colorData,
                ["Color"] = hex,
                ["Brightness"] = brightness
            },
            payload,
            metrics));
    }
}
