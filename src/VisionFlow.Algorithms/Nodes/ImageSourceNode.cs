using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>图像源：支持本地图片与内置合成测试图，便于无素材环境直接运行示例。</summary>
[AlgorithmNode("image.source")]
public sealed class ImageSourceNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.source",
        DisplayName = "图像源",
        Category = "采集",
        Description = "读取本地图片，或生成带矩形、圆、三角形与文字的合成测试图。",
        Icon = "ImageOutline",
        AccentColor = "#26A69A",
        Inputs = new List<PortDefinition>(),
        Outputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("SourceType", "来源", new[] { "Synthetic", "File" }, "Synthetic"),
            ParameterDefinition.File("FilePath", "图片路径"),
            ParameterDefinition.Integer("Width", "合成宽度", 960, 64, 8192, 8, "px"),
            ParameterDefinition.Integer("Height", "合成高度", 640, 64, 8192, 8, "px"),
            ParameterDefinition.Text("Background", "背景色 (B,G,R)", "32, 36, 44")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        context.Report(0.1);
        var sourceType = context.Parameters.GetString("SourceType", "Synthetic");

        Mat image;
        if (string.Equals(sourceType, "File", StringComparison.OrdinalIgnoreCase))
        {
            var path = context.Parameters.GetString("FilePath");
            if (string.IsNullOrWhiteSpace(path))
            {
                return Task.FromResult(Fail("未配置图片路径：请在属性面板选择图片，或把“来源”切换为 Synthetic（合成测试图）"));
            }

            if (!File.Exists(path))
            {
                return Task.FromResult(Fail($"图片不存在：{path}。请检查路径，或把“来源”切换为 Synthetic（合成测试图）"));
            }

            image = Cv2.ImRead(path, ImreadModes.Color);
            if (image.Empty())
            {
                image.Dispose();
                return Task.FromResult(Fail($"图片读取失败：{path}。文件可能已损坏或不是受支持的图像格式"));
            }
        }
        else
        {
            image = CreateSyntheticImage(context);
        }

        context.Report(0.9);
        var payload = Wrap(image);
        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?> { ["Image"] = payload },
            payload,
            new Dictionary<string, double>
            {
                ["Width"] = image.Width,
                ["Height"] = image.Height,
                ["Channels"] = image.Channels()
            }));
    }

    private static Mat CreateSyntheticImage(NodeExecutionContext context)
    {
        var width = Math.Clamp(context.Parameters.GetInt("Width", 960), 64, 8192);
        var height = Math.Clamp(context.Parameters.GetInt("Height", 640), 64, 8192);
        var background = ParseBgr(context.Parameters.GetString("Background", "32, 36, 44"), new Scalar(44, 36, 32));

        var image = new Mat(height, width, MatType.CV_8UC3, background);

        // 工业视觉常见的金属件轮廓：矩形 + 圆 + 三角形。
        var rect = new Rect((int)(width * 0.10), (int)(height * 0.22), (int)(width * 0.34), (int)(height * 0.44));
        Cv2.Rectangle(image, rect, new Scalar(215, 215, 220), -1, LineTypes.AntiAlias);
        Cv2.Rectangle(image, rect, new Scalar(250, 250, 250), 2, LineTypes.AntiAlias);

        var center = new Point((int)(width * 0.68), (int)(height * 0.40));
        var radius = (int)(Math.Min(width, height) * 0.16);
        Cv2.Circle(image, center, radius, new Scalar(120, 200, 255), -1, LineTypes.AntiAlias);
        Cv2.Circle(image, center, radius, new Scalar(160, 235, 255), 2, LineTypes.AntiAlias);

        var triangle = new[]
        {
            new Point((int)(width * 0.52), (int)(height * 0.90)),
            new Point((int)(width * 0.66), (int)(height * 0.58)),
            new Point((int)(width * 0.80), (int)(height * 0.90))
        };
        Cv2.FillConvexPoly(image, triangle, new Scalar(255, 170, 90), LineTypes.AntiAlias);
        Cv2.Polylines(image, new[] { triangle }, true, new Scalar(255, 200, 140), 2, LineTypes.AntiAlias);

        Cv2.PutText(image, "VISION FLOW / SYNTHETIC TARGET", new Point(24, 52),
            HersheyFonts.HersheySimplex, 0.9, new Scalar(180, 185, 195), 2, LineTypes.AntiAlias);
        Cv2.PutText(image, $"FRAME {width}x{height}", new Point(24, height - 24),
            HersheyFonts.HersheyPlain, 1.0, new Scalar(150, 155, 165), 1, LineTypes.AntiAlias);

        using var noise = new Mat(height, width, MatType.CV_8UC3);
        Cv2.Randn(noise, new Scalar(8, 8, 8), new Scalar(4, 4, 4));
        Cv2.Add(image, noise, image);

        return image;
    }
}
