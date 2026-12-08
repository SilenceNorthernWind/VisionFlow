using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 相机取图节点：通过 OpenCvSharp VideoCapture 打开本机摄像头，预热后抓取一帧；
/// 可选在同一个节点内完成 YOLO 检测/分割，输出标注图与检测结果。
/// 双击节点可打开实时视频 + YOLO 预览窗口。
/// </summary>
[AlgorithmNode("image.camera")]
public sealed class CameraSourceNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.camera",
        DisplayName = "相机取图",
        Category = "采集",
        Description = "打开本机摄像头抓取一帧，可同时启用 YOLO 检测/分割；双击节点查看实时视频与推理结果。",
        Icon = "Camera",
        AccentColor = "#26A69A",
        Inputs = new List<PortDefinition>(),
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("RawImage", "原始图", "Image", true),
            new("SavedPath", "保存路径", "Text", true),
            new("FrameIndex", "帧序号", "Number"),
            new("CaptureFps", "采集帧率", "Number"),
            new("Width", "宽度", "Number"),
            new("Height", "高度", "Number"),
            new("Count", "检测数量", "Number", true),
            new("Detections", "检测结果", "Text", true),
            new("Classes", "类别汇总", "Text", true),
            new("Mask", "分割掩码", "Image", true),
            new("TaskType", "模型任务", "Text", true),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Integer("CameraIndex", "相机序号", 0, 0, 32, 1, null, "0 通常是默认摄像头"),
            ParameterDefinition.Integer("CaptureWidth", "采集宽", 0, 0, 8192, 1, "px", "0 表示使用相机默认值"),
            ParameterDefinition.Integer("CaptureHeight", "采集高", 0, 0, 8192, 1, "px", "0 表示使用相机默认值"),
            ParameterDefinition.Number("CaptureFps", "采集帧率", 0, 0, 240, 1, "fps", "0 表示使用相机默认值"),
            ParameterDefinition.Choice("Backend", "采集后端", new[] { "自动", "DirectShow", "MSMF" }, "自动"),
            ParameterDefinition.Integer("WarmupFrames", "预热帧数", 3, 0, 60, 1, null, "丢弃开头曝光不稳定的帧"),
            ParameterDefinition.File("SnapshotPath", "抓拍保存路径", "可选，留空则不保存。支持 .png/.jpg"),
            ParameterDefinition.Boolean("EnableYolo", "启用 YOLO 检测", false),
            ParameterDefinition.File("ModelPath", "YOLO .onnx 模型", "启用 YOLO 时必填。"),
            ParameterDefinition.Integer("InputSize", "YOLO 输入尺寸", 640, 32, 4096, 32, "px"),
            ParameterDefinition.Number("Confidence", "置信度阈值", 0.25, 0.01, 0.99, 0.01),
            ParameterDefinition.Number("NmsThreshold", "IoU / NMS 阈值", 0.45, 0.01, 0.99, 0.01),
            ParameterDefinition.Number("PixelConfidence", "掩码像素阈值", 0.5, 0.05, 0.95, 0.05),
            ParameterDefinition.Number("MaskAlpha", "掩码透明度", 0.45, 0.05, 1, 0.05),
            ParameterDefinition.Choice("Task", "模型任务", new[] { "自动", "目标检测", "实例分割" }, "自动"),
            ParameterDefinition.File("ClassNamesPath", "类别名称文件"),
            ParameterDefinition.Text("ClassNames", "类别名称", string.Empty, "逗号分隔，如 person,car"),
            ParameterDefinition.Integer("MaxDetections", "最多检测数", 100, 1, 1000, 1),
            ParameterDefinition.Boolean("DrawLabels", "绘制类别标签", true)
        }
    };

    public override async Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var index = Math.Clamp(context.Parameters.GetInt("CameraIndex", 0), 0, 32);
        var width = context.Parameters.GetInt("CaptureWidth", 0);
        var height = context.Parameters.GetInt("CaptureHeight", 0);
        var fps = context.Parameters.GetDouble("CaptureFps", 0);
        var backend = context.Parameters.GetString("Backend", "自动");
        var warmup = context.Parameters.GetInt("WarmupFrames", 3);

        context.Report(0.05, "正在连接相机");
        using var session = CameraSession.Open(index, width, height, fps, backend, warmup);
        if (session is null)
        {
            return NodeResult.Failure(
                $"无法打开相机 {index}。请检查设备是否被占用、系统相机权限是否开启，或尝试切换采集后端。");
        }

        using var frame = new Mat();
        context.Report(0.35, "正在抓取画面");
        var started = DateTimeOffset.Now;
        if (!session.Read(frame))
        {
            return NodeResult.Failure($"相机 {index} 已连接，但读取画面失败。");
        }

        var elapsed = Math.Max(1, (DateTimeOffset.Now - started).TotalMilliseconds);
        var captureFps = 1000d / elapsed;
        using var raw = frame.Clone();
        var payload = Wrap(raw.Clone());
        var savedPath = SaveSnapshot(context, raw);

        context.Report(0.55, "正在处理画面");
        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Image"] = payload,
            ["RawImage"] = Wrap(raw.Clone()),
            ["SavedPath"] = savedPath,
            ["FrameIndex"] = 1d,
            ["CaptureFps"] = captureFps,
            ["Width"] = (double)raw.Width,
            ["Height"] = (double)raw.Height,
            ["Count"] = 0d,
            ["Detections"] = string.Empty,
            ["Classes"] = string.Empty,
            ["Mask"] = null,
            ["TaskType"] = "camera",
            ["Success"] = "true"
        };

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Width"] = raw.Width,
            ["Height"] = raw.Height,
            ["CameraIndex"] = index,
            ["CaptureFps"] = captureFps
        };

        if (context.Parameters.GetBool("EnableYolo"))
        {
            var yolo = new YoloDetectNode();
            var yoloContext = new NodeExecutionContext
            {
                RunId = context.RunId,
                Node = new NodeDefinition { Name = $"{context.Node.Name}-YOLO", TypeKey = "ai.yolo" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Image"] = raw
                },
                Parameters = context.Parameters,
                Progress = context.Progress,
                CancellationToken = context.CancellationToken,
                SharedState = context.SharedState
            };

            var detection = await yolo.ExecuteAsync(yoloContext).ConfigureAwait(false);
            if (!detection.Success)
            {
                outputs["Success"] = "false";
                outputs["Detections"] = detection.Error ?? "YOLO 推理失败";
                context.Report(1);
                return NodeResult.Ok(outputs, payload, metrics);
            }

            outputs["Image"] = detection.Outputs.GetValueOrDefault("Image") ?? payload;
            outputs["Count"] = detection.Outputs.GetValueOrDefault("Count") ?? 0d;
            outputs["Detections"] = detection.Outputs.GetValueOrDefault("Detections") ?? string.Empty;
            outputs["Classes"] = detection.Outputs.GetValueOrDefault("Classes") ?? string.Empty;
            outputs["Mask"] = detection.Outputs.GetValueOrDefault("Mask");
            outputs["TaskType"] = detection.Outputs.GetValueOrDefault("TaskType") ?? "detection";

            foreach (var pair in detection.Metrics)
            {
                metrics[pair.Key] = pair.Value;
            }
        }

        context.Report(1);
        return NodeResult.Ok(outputs, outputs["Image"] as OpenCvImagePayload, metrics);
    }

    private static string SaveSnapshot(NodeExecutionContext context, Mat image)
    {
        var path = context.Parameters.GetString("SnapshotPath");
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            Cv2.ImWrite(path, image);
            return path;
        }
        catch
        {
            return string.Empty;
        }
    }
}