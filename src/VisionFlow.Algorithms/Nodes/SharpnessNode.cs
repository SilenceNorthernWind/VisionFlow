using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 清晰度评估：用拉普拉斯方差、Tenengrad 或 Brenner 指标评价对焦质量，
/// 可用于自动对焦、图像筛选与成像质量监控。
/// </summary>
[AlgorithmNode("image.sharpness")]
public sealed class SharpnessNode : AlgorithmNodeBase
{
    private static readonly string[] Modes = { "拉普拉斯方差", "Tenengrad", "Brenner" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.sharpness",
        DisplayName = "清晰度评估",
        Category = "图像处理",
        Description = "计算拉普拉斯方差、Tenengrad 或 Brenner 清晰度指标，并按阈值判定。",
        Icon = "FocusField",
        AccentColor = "#FFB300",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Score", "清晰度得分", "Number"),
            new("Threshold", "判定阈值", "Number"),
            new("Passed", "是否清晰", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "评价方式", Modes, "拉普拉斯方差"),
            ParameterDefinition.Number("MinScore", "清晰度下限", 100, 0, 1_000_000, 1),
            ParameterDefinition.Boolean("Draw", "绘制结果", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var gray = EnsureGray(roi.Image);

        var mode = context.Parameters.GetString("Mode", "拉普拉斯方差");
        double score;

        switch (mode)
        {
            case "Tenengrad":
            {
                using var dx = new Mat();
                using var dy = new Mat();
                using var magnitude = new Mat();
                Cv2.Sobel(gray, dx, MatType.CV_64F, 1, 0, 3);
                Cv2.Sobel(gray, dy, MatType.CV_64F, 0, 1, 3);
                Cv2.Magnitude(dx, dy, magnitude);
                Cv2.MeanStdDev(magnitude, out _, out var stdDev);
                score = stdDev.Val0 * stdDev.Val0;
                break;
            }

            case "Brenner":
            {
                var sum = 0d;
                var count = 0;
                for (var y = 0; y < gray.Rows; y++)
                {
                    for (var x = 0; x + 2 < gray.Cols; x += 2)
                    {
                        var diff = gray.At<byte>(y, x + 2) - gray.At<byte>(y, x);
                        sum += diff * (double)diff;
                        count++;
                    }
                }

                score = count == 0 ? 0 : sum / count;
                break;
            }

            default:
            {
                using var laplacian = new Mat();
                Cv2.Laplacian(gray, laplacian, MatType.CV_64F);
                Cv2.MeanStdDev(laplacian, out _, out var stdDev);
                score = stdDev.Val0 * stdDev.Val0;
                break;
            }
        }

        var minScore = context.Parameters.GetDouble("MinScore", 100);
        var passed = score >= minScore ? 1d : 0d;

        var annotated = EnsureBgr(roi.Image);
        if (context.Parameters.GetBool("Draw", true))
        {
            var label = $"SHARP {score:0.##} (min {minScore:0.##})";
            Cv2.Rectangle(annotated, new Rect(8, 8, Math.Min(320, annotated.Width - 16), 34), new Scalar(28, 28, 28), -1);
            Cv2.PutText(annotated, label, new Point(16, 32), HersheyFonts.HersheyPlain, 0.85,
                passed > 0 ? new Scalar(80, 230, 120) : new Scalar(60, 60, 235), 1, LineTypes.AntiAlias);
        }

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Score"] = score,
            ["Threshold"] = minScore,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Score"] = score,
                ["Threshold"] = minScore,
                ["Passed"] = passed
            },
            payload,
            metrics));
    }
}