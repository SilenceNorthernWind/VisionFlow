using VisionFlow.Core.Models;

namespace VisionFlow.Core.Runtime;

/// <summary>内置示例流程：合成图像 → 灰度 → 滤波 → 阈值 → 轮廓测量 / 边缘 → 形状识别。</summary>
public static class SampleWorkflows
{
    public static WorkflowDefinition CreateInspectionDemo()
    {
        var workflow = new WorkflowDefinition
        {
            Id = "demo-inspection",
            Name = "零件轮廓检测示例",
            Description = "无需外部图片即可运行：程序合成测试图像，完成灰度、滤波、阈值、轮廓测量与形状识别。"
        };

        var source = Add(workflow, "image.source", "图像源", 60, 220, new()
        {
            ["SourceType"] = "Synthetic",
            ["Width"] = "960",
            ["Height"] = "640",
            ["Background"] = "32, 36, 44"
        });

        var gray = Add(workflow, "image.gray", "灰度化", 320, 160, new());

        var blur = Add(workflow, "image.blur", "高斯滤波", 560, 160, new()
        {
            ["Kernel"] = "5",
            ["Sigma"] = "0"
        });

        var threshold = Add(workflow, "image.threshold", "二值化", 800, 160, new()
        {
            ["Threshold"] = "120",
            ["MaxValue"] = "255",
            ["Mode"] = "Binary",
            ["Invert"] = "false"
        });

        var contours = Add(workflow, "vision.contours", "轮廓测量", 1060, 60, new()
        {
            ["MinArea"] = "400",
            ["Draw"] = "true"
        });

        var edge = Add(workflow, "image.edge", "边缘检测", 800, 340, new()
        {
            ["LowThreshold"] = "60",
            ["HighThreshold"] = "160",
            ["Aperture"] = "3"
        });

        var shapes = Add(workflow, "vision.shape", "形状识别", 1060, 340, new()
        {
            ["MinArea"] = "400",
            ["Epsilon"] = "0.03",
            ["Draw"] = "true"
        });

        var report = Add(workflow, "comm.tcp", "结果上报", 1320, 220, new()
        {
            ["Host"] = "127.0.0.1",
            ["Port"] = "9000",
            ["Message"] = "VISION_OK"
        });

        Connect(workflow, source, "Image", gray, "Image");
        Connect(workflow, gray, "Image", blur, "Image");
        Connect(workflow, blur, "Image", threshold, "Image");
        Connect(workflow, threshold, "Image", contours, "Image");
        Connect(workflow, blur, "Image", edge, "Image");
        Connect(workflow, edge, "Image", shapes, "Image");
        Connect(workflow, contours, "Image", report, "Data");
        Connect(workflow, shapes, "Image", report, "Image");

        return workflow;
    }

    private static NodeDefinition Add(
        WorkflowDefinition workflow,
        string typeKey,
        string name,
        double x,
        double y,
        Dictionary<string, string> parameters)
    {
        var node = new NodeDefinition
        {
            TypeKey = typeKey,
            Name = name,
            X = x,
            Y = y,
            Parameters = new Dictionary<string, string>(parameters, StringComparer.OrdinalIgnoreCase)
        };

        workflow.Nodes.Add(node);
        return node;
    }

    private static void Connect(
        WorkflowDefinition workflow,
        NodeDefinition source,
        string sourcePort,
        NodeDefinition target,
        string targetPort)
        => workflow.Edges.Add(new EdgeDefinition
        {
            SourceNodeId = source.Id,
            SourcePort = sourcePort,
            TargetNodeId = target.Id,
            TargetPort = targetPort
        });
}
