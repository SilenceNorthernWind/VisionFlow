using System.Globalization;
using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 视觉标记识别：识别附着在工装/托盘上的二维码标记，解算中心与旋转角度，
/// 并把位姿写入本次运行的共享状态，供后续 ROI、卡尺与测量节点跟随目标移动。
/// </summary>
[AlgorithmNode("vision.marker")]
public sealed class MarkerNode : AlgorithmNodeBase
{
    private sealed record Marker(string Id, Point2f[] Points, double Angle);

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.marker",
        DisplayName = "视觉标记",
        Category = "定位",
        Description = "识别二维码工装标记，输出编号、中心与角度，并可作为位置修正驱动下游区域跟随。",
        Icon = "Qrcode",
        AccentColor = "#00897B",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Id", "标记编号", "Text"),
            new("X", "中心 X", "Number"),
            new("Y", "中心 Y", "Number"),
            new("Angle", "角度", "Number"),
            new("Count", "标记数量", "Number"),
            new("Pose", "位姿", "Pose"),
            new("Details", "明细", "Text"),
            new("Passed", "是否找到", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("Prefix", "标记前缀", "MARK", "二维码内容以该前缀开头时，去掉前缀作为编号；留空表示使用完整内容。"),
            ParameterDefinition.Number("ReferenceX", "基准 X", 0, -1_000_000, 1_000_000, 1, "px"),
            ParameterDefinition.Number("ReferenceY", "基准 Y", 0, -1_000_000, 1_000_000, 1, "px"),
            ParameterDefinition.Number("AngleOffset", "角度补偿", 0, -360, 360, 0.1, "°"),
            ParameterDefinition.Boolean("UseMarkerPose", "写入位置修正", true,
                "勾选后后续节点的 ROI 会跟随标记的中心与角度。"),
            ParameterDefinition.Boolean("Draw", "绘制标记", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        var bgr = EnsureBgr(roi.Image);
        var prefix = context.Parameters.GetString("Prefix", "MARK").Trim();
        var markers = new List<Marker>();
        string? error = null;

        try
        {
            using var detector = new QRCodeDetector();
            if (detector.DetectMulti(bgr, out var points) && points.Length >= 4)
            {
                detector.DecodeMulti(bgr, points, out var decoded);
                for (var i = 0; i < decoded.Length && (i + 1) * 4 <= points.Length; i++)
                {
                    var content = decoded[i]?.Trim() ?? string.Empty;
                    if (content.Length == 0) continue;

                    var id = string.IsNullOrEmpty(prefix)
                        ? content
                        : content.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                            ? content[prefix.Length..].TrimStart(':', '-', '_', ' ')
                            : content;

                    var quad = points.Skip(i * 4).Take(4).ToArray();
                    var angle = Math.Atan2(quad[1].Y - quad[0].Y, quad[1].X - quad[0].X) * 180 / Math.PI;
                    markers.Add(new Marker(id, quad, angle));
                }
            }
        }
        catch (Exception ex)
        {
            error = $"标记识别失败：{ex.Message}";
        }

        var annotated = bgr.Clone();
        var referenceX = context.Parameters.GetDouble("ReferenceX", 0);
        var referenceY = context.Parameters.GetDouble("ReferenceY", 0);
        var angleOffset = context.Parameters.GetDouble("AngleOffset", 0);

        var first = markers.FirstOrDefault();
        var centerX = 0d;
        var centerY = 0d;
        var angleValue = 0d;

        if (first is not null && first.Points.Length >= 4)
        {
            centerX = first.Points.Average(p => (double)p.X) + roi.Rect.X;
            centerY = first.Points.Average(p => (double)p.Y) + roi.Rect.Y;
            angleValue = first.Angle + angleOffset;

            if (context.Parameters.GetBool("UseMarkerPose", true))
            {
                context.SharedState[RunSharedKeys.PoseCorrection] = new PoseOffset
                {
                    DeltaX = centerX - referenceX,
                    DeltaY = centerY - referenceY,
                    AngleDegrees = angleValue,
                    Scale = 1,
                    ReferenceX = referenceX,
                    ReferenceY = referenceY
                };
            }
        }

        if (context.Parameters.GetBool("Draw", true))
        {
            foreach (var marker in markers)
            {
                var polygon = marker.Points
                    .Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y)))
                    .ToArray();
                Cv2.Polylines(annotated, new[] { polygon }, true, new Scalar(80, 220, 160), 2, LineTypes.AntiAlias);
                Cv2.PutText(annotated, DnnModelSupport.AsciiLabel(marker.Id),
                    new Point(polygon.Min(p => p.X), Math.Max(12, polygon.Min(p => p.Y) - 6)),
                    HersheyFonts.HersheyPlain, 0.6, new Scalar(140, 255, 200), 1, LineTypes.AntiAlias);
            }
        }

        var poseJson = first is null
            ? string.Empty
            : JsonSerializer.Serialize(new
            {
                id = first.Id,
                x = centerX,
                y = centerY,
                angle = angleValue,
                referenceX,
                referenceY
            });

        var details = JsonSerializer.Serialize(markers.Select(m => new
        {
            id = m.Id,
            x = m.Points.Average(p => (double)p.X) + roi.Rect.X,
            y = m.Points.Average(p => (double)p.Y) + roi.Rect.Y,
            angle = m.Angle + angleOffset
        }));

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Count"] = markers.Count,
            ["X"] = centerX,
            ["Y"] = centerY,
            ["Angle"] = angleValue,
            ["Passed"] = first is null ? 0 : 1
        };
        roi.AddMetrics(metrics);

        var result = NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["Id"] = first?.Id ?? string.Empty,
                ["X"] = centerX,
                ["Y"] = centerY,
                ["Angle"] = angleValue,
                ["Count"] = (double)markers.Count,
                ["Pose"] = first is null ? null : new PoseData(centerX, centerY, angleValue, 1),
                ["PoseText"] = poseJson,
                ["Details"] = details,
                ["Passed"] = first is null ? 0d : 1d
            },
            payload,
            metrics);

        if (error is not null)
        {
            result.Details = error;
        }

        return Task.FromResult(result);
    }
}