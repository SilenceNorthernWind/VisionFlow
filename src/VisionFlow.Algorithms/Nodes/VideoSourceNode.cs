using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 视频取帧：从本地视频文件读取指定帧，支持固定帧、按时间与递增帧三种模式。
/// 递增模式会把游标写入共享状态，配合循环节点即可逐帧处理整段视频。
/// </summary>
[AlgorithmNode("image.video")]
public sealed class VideoSourceNode : AlgorithmNodeBase
{
    private static readonly string[] Modes = { "固定帧", "按时间", "递增帧" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.video",
        DisplayName = "视频取帧",
        Category = "采集",
        Description = "从本地视频读取一帧；递增帧模式可在循环中逐帧遍历视频，输出帧索引与时间戳。",
        Icon = "VideoOutline",
        AccentColor = "#26A69A",
        Inputs = new List<PortDefinition>(),
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("FrameIndex", "帧索引", "Number"),
            new("FrameCount", "总帧数", "Number"),
            new("TimeMs", "时间戳", "Number"),
            new("Fps", "帧率", "Number"),
            new("Width", "宽", "Number"),
            new("Height", "高", "Number"),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.File("VideoPath", "视频路径", "支持 MP4/AVI/MKV 等 OpenCV 可解码的格式。"),
            ParameterDefinition.Choice("Mode", "取帧方式", Modes, "固定帧"),
            ParameterDefinition.Integer("FrameIndex", "起始帧", 0, 0, 10_000_000, 1, "帧"),
            ParameterDefinition.Integer("TimeMs", "时间位置", 0, 0, 86_400_000, 10, "ms",
                "按时间模式使用，换算为对应帧索引。"),
            ParameterDefinition.Integer("Step", "递进步长", 1, 1, 10_000, 1, "帧",
                "递增帧模式每次运行前进的帧数。"),
            ParameterDefinition.Boolean("Loop", "越界后循环", false,
                "帧索引超过总帧数时回到开头；关闭则返回失败。")
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var path = context.Parameters.GetString("VideoPath");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return Task.FromResult(Fail($"视频不存在：{path}。请在属性面板选择视频文件。"));
        }

        try
        {
            using var capture = new VideoCapture(path);
            if (!capture.IsOpened())
            {
                return Task.FromResult(Fail($"无法打开视频：{path}。请确认编码格式受 OpenCV 支持。"));
            }

            context.Report(0.15);

            var frameCount = (int)Math.Round(capture.Get(VideoCaptureProperties.FrameCount));
            var fps = capture.Get(VideoCaptureProperties.Fps);
            if (fps <= 0 || double.IsNaN(fps))
            {
                fps = 25;
            }

            var mode = context.Parameters.GetString("Mode", "固定帧");
            var cursorKey = $"video.cursor:{context.Node.Id}";
            var frameIndex = mode switch
            {
                "按时间" => (int)Math.Round(context.Parameters.GetInt("TimeMs") / 1000d * fps),
                "递增帧" => ReadCursor(context.SharedState, cursorKey, context.Parameters.GetInt("FrameIndex")),
                _ => context.Parameters.GetInt("FrameIndex")
            };

            if (mode == "递增帧")
            {
                var step = Math.Max(1, context.Parameters.GetInt("Step", 1));
                context.SharedState[cursorKey] = frameIndex + step;
            }

            if (frameCount > 0 && frameIndex >= frameCount)
            {
                if (context.Parameters.GetBool("Loop"))
                {
                    frameIndex %= frameCount;
                }
                else
                {
                    return Task.FromResult(Fail($"帧索引 {frameIndex} 超出视频总帧数 {frameCount}。可启用“越界后循环”。"));
                }
            }

            if (!capture.Set(VideoCaptureProperties.PosFrames, frameIndex))
            {
                return Task.FromResult(Fail($"无法定位到第 {frameIndex} 帧。"));
            }

            using var frame = new Mat();
            if (!capture.Read(frame) || frame.Empty())
            {
                return Task.FromResult(Fail($"读取第 {frameIndex} 帧失败。"));
            }

            var timeMs = fps > 0 ? frameIndex / fps * 1000d : 0;
            context.Report(1);

            var payload = Wrap(frame.Clone());
            var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["FrameIndex"] = frameIndex,
                ["FrameCount"] = frameCount,
                ["Fps"] = fps,
                ["TimeMs"] = timeMs,
                ["Width"] = frame.Width,
                ["Height"] = frame.Height,
                ["Success"] = 1
            };

            return Task.FromResult(NodeResult.Ok(
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Image"] = payload,
                    ["FrameIndex"] = (double)frameIndex,
                    ["FrameCount"] = (double)frameCount,
                    ["TimeMs"] = timeMs,
                    ["Fps"] = fps,
                    ["Width"] = (double)frame.Width,
                    ["Height"] = (double)frame.Height,
                    ["Success"] = "true"
                },
                payload,
                metrics));
        }
        catch (Exception ex)
        {
            return Task.FromResult(Fail($"视频取帧失败：{ex.Message}"));
        }
    }

    private static int ReadCursor(IDictionary<string, object?> shared, string key, int fallback)
    {
        if (!shared.TryGetValue(key, out var value) || value is null)
        {
            return fallback;
        }

        return value switch
        {
            int number => number,
            long number => (int)number,
            double number => (int)Math.Round(number),
            string text when int.TryParse(text, out var parsed) => parsed,
            _ => fallback
        };
    }
}
