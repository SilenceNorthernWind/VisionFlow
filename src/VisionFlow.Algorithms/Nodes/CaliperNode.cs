using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 亚像素卡尺：沿水平或垂直方向统计灰度梯度，提取边缘并做抛物线插值，
/// 输出边缘位置与边缘对距离，可作为尺寸测量的基础工具。
/// </summary>
[AlgorithmNode("vision.caliper")]
public sealed class CaliperNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.caliper",
        DisplayName = "卡尺测量",
        Category = "测量",
        Description = "在 ROI 内沿指定方向扫描灰度梯度，亚像素定位边缘并输出边缘对距离。",
        Icon = "Ruler",
        AccentColor = "#00ACC1",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("EdgeCount", "边缘数", "Number"),
            new("Edge1", "第一边缘", "Number"),
            new("Edge2", "第二边缘", "Number"),
            new("Distance", "边缘距离", "Number"),
            new("Score", "梯度强度", "Number"),
            new("Details", "边缘明细", "Text"),
            new("Passed", "是否找到边缘对", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Direction", "扫描方向", new[] { "水平扫描", "垂直扫描" }, "水平扫描"),
            ParameterDefinition.Choice("Polarity", "边缘极性", new[] { "任意", "由暗到亮", "由亮到暗" }, "任意"),
            ParameterDefinition.Number("GradientThreshold", "梯度阈值", 12, 0, 1000, 1),
            ParameterDefinition.Number("MinDistance", "最小边缘间距", 3, 0, 10_000, 1, "px"),
            ParameterDefinition.Choice("Select", "主边缘", new[] { "第一条", "第二条", "最强" }, "第一条"),
            ParameterDefinition.Number("MinWidth", "距离下限", 0, 0, 100_000, 0.1, "px",
                "边缘对距离小于该值时判定不合格。"),
            ParameterDefinition.Number("MaxWidth", "距离上限", 100_000, 0, 100_000, 0.1, "px"),
            ParameterDefinition.Boolean("Draw", "绘制边缘", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var gray = EnsureGray(roi.Image);

        var horizontal = !string.Equals(context.Parameters.GetString("Direction", "水平扫描"), "垂直扫描",
            StringComparison.OrdinalIgnoreCase);
        var polarity = context.Parameters.GetString("Polarity", "任意");
        var threshold = Math.Max(0, context.Parameters.GetDouble("GradientThreshold", 12));
        var minDistance = Math.Max(0, context.Parameters.GetInt("MinDistance", 3));
        var draw = context.Parameters.GetBool("Draw", true);

        context.Report(0.2);

        using var gradient = new Mat();
        using var profileMat = new Mat();
        if (horizontal)
        {
            Cv2.Sobel(gray, gradient, MatType.CV_32F, 1, 0, 3);
            Cv2.Reduce(gradient, profileMat, ReduceDimension.Row, ReduceTypes.Avg, MatType.CV_32F);
        }
        else
        {
            Cv2.Sobel(gray, gradient, MatType.CV_32F, 0, 1, 3);
            Cv2.Reduce(gradient, profileMat, ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_32F);
        }

        var profile = new double[profileMat.Cols * profileMat.Rows];
        profileMat.GetArray(out float[] floats);
        for (var i = 0; i < floats.Length && i < profile.Length; i++)
        {
            profile[i] = floats[i];
        }

        var edges = FindEdges(profile, polarity, threshold, minDistance);
        context.Report(0.75);

        var annotated = EnsureBgr(roi.Image);
        if (draw)
        {
            foreach (var edge in edges)
            {
                var position = (int)Math.Round(edge.Position);
                if (horizontal)
                {
                    Cv2.Line(annotated, new Point(position, 0), new Point(position, annotated.Height - 1),
                        new Scalar(0, 220, 255), 1);
                }
                else
                {
                    Cv2.Line(annotated, new Point(0, position), new Point(annotated.Width - 1, position),
                        new Scalar(0, 220, 255), 1);
                }
            }
        }

        var select = context.Parameters.GetString("Select", "第一条");
        var ordered = edges.OrderBy(e => e.Position).ToList();
        var primary = select switch
        {
            "第二条" when ordered.Count >= 2 => ordered[1],
            "最强" => edges.OrderByDescending(e => e.Strength).FirstOrDefault() ?? ordered.FirstOrDefault(),
            _ => ordered.FirstOrDefault()
        };

        var secondary = primary is null
            ? null
            : edges.Where(e => !ReferenceEquals(e, primary))
                .OrderBy(e => Math.Abs(e.Position - primary.Position))
                .FirstOrDefault();

        var edge1 = primary?.Position ?? 0;
        var edge2 = secondary?.Position ?? 0;
        var distance = secondary is null ? 0 : Math.Abs(edge2 - edge1);
        var score = primary?.Strength ?? 0;

        // 把 ROI 内坐标映射回原图坐标。
        if (horizontal)
        {
            edge1 += roi.Rect.X;
            edge2 += roi.Rect.X;
        }
        else
        {
            edge1 += roi.Rect.Y;
            edge2 += roi.Rect.Y;
        }

        var minWidth = context.Parameters.GetDouble("MinWidth", 0);
        var maxWidth = context.Parameters.GetDouble("MaxWidth", 100_000);
        var passed = secondary is not null && distance >= minWidth && distance <= maxWidth ? 1d : 0d;

        var payload = Wrap(annotated);
        context.Report(1);

        var details = JsonSerializer.Serialize(new
        {
            direction = horizontal ? "horizontal" : "vertical",
            edges = edges.Select(e => new { position = e.Position, strength = e.Strength }).ToArray(),
            edge1,
            edge2,
            distance
        });

        var metrics = new Dictionary<string, double>
        {
            ["EdgeCount"] = edges.Count,
            ["Edge1"] = edge1,
            ["Edge2"] = edge2,
            ["Distance"] = distance,
            ["Score"] = score,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["EdgeCount"] = edges.Count,
                ["Edge1"] = edge1,
                ["Edge2"] = edge2,
                ["Distance"] = distance,
                ["Score"] = score,
                ["Details"] = details,
                ["Passed"] = passed
            },
            payload,
            metrics));
    }

    private static List<EdgePoint> FindEdges(double[] profile, string polarity, double threshold, int minDistance)
    {
        var edges = new List<EdgePoint>();

        for (var i = 1; i < profile.Length - 1; i++)
        {
            var value = profile[i];
            var abs = Math.Abs(value);
            if (abs < threshold || abs <= Math.Abs(profile[i - 1]) || abs < Math.Abs(profile[i + 1]))
            {
                continue;
            }

            if (polarity == "由暗到亮" && value <= 0) continue;
            if (polarity == "由亮到暗" && value >= 0) continue;

            var a = Math.Abs(profile[i - 1]);
            var b = abs;
            var c = Math.Abs(profile[i + 1]);
            var denominator = a - 2 * b + c;
            var offset = Math.Abs(denominator) < 1e-6 ? 0 : 0.5 * (a - c) / denominator;
            offset = Math.Clamp(offset, -0.5, 0.5);

            var position = i + offset;
            if (edges.Count > 0 && position - edges[^1].Position < minDistance)
            {
                if (abs > edges[^1].Strength)
                {
                    edges[^1] = new EdgePoint(position, abs);
                }

                continue;
            }

            edges.Add(new EdgePoint(position, abs));
        }

        return edges;
    }

    private sealed record EdgePoint(double Position, double Strength);
}