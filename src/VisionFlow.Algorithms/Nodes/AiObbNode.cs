using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 旋转目标检测：解析 YOLO-OBB 类 ONNX 输出，还原带角度的旋转框，
/// 可用于工件姿态、料盘定位与计数，并把结果交给通信或下游测量流程。
/// </summary>
[AlgorithmNode("ai.obb")]
public sealed class AiObbNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "ai.obb",
        DisplayName = "旋转目标检测",
        Category = "AI",
        Description = "执行 OBB/旋转框 ONNX 推理，输出目标中心、宽高、角度、置信度与旋转框坐标。",
        Icon = "AngleAcute",
        AccentColor = "#7E57C2",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "输入图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Count", "目标数量", "Number"),
            new("BestScore", "最高置信度", "Number"),
            new("BestAngle", "最高目标角度", "Number"),
            new("Detections", "检测明细", "Text"),
            new("Passed", "是否检出", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.OnnxModel("ModelPath", ".onnx 模型路径", "YOLO-OBB 或自定义旋转框模型。"),
            ParameterDefinition.File("LabelPath", "类别名称文件", "文本文件|*.txt;*.names;*.labels|所有文件|*.*", "可选，每行一个类别名称。"),
            ParameterDefinition.Integer("InputWidth", "输入宽度", 1024, 16, 8192, 1, "px"),
            ParameterDefinition.Integer("InputHeight", "输入高度", 1024, 16, 8192, 1, "px"),
            ParameterDefinition.Number("Scale", "像素缩放", 1d / 255d, 0.000001, 1000, 0.0001),
            ParameterDefinition.Text("Mean", "均值 (B,G,R)", "0,0,0"),
            ParameterDefinition.Boolean("SwapRB", "交换 R/B 通道", true),
            ParameterDefinition.Text("OutputName", "输出层名称", string.Empty, "留空使用模型默认输出层。"),
            ParameterDefinition.Integer("ClassCount", "类别数量", 1, 1, 1000, 1),
            ParameterDefinition.Boolean("HasAngle", "输出包含角度", true),
            ParameterDefinition.Boolean("AngleInDegrees", "角度单位为度", false),
            ParameterDefinition.Number("Confidence", "置信度阈值", 0.25, 0, 1, 0.01),
            ParameterDefinition.Integer("MaxDetections", "最大目标数", 100, 1, 10000, 1),
            ParameterDefinition.Boolean("Draw", "绘制旋转框", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var modelPath = context.Parameters.GetString("ModelPath");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            return Task.FromResult(NodeResult.Failure(".onnx 模型不存在，请在属性面板中选择旋转框模型。", modelPath));
        }

        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        using var bgr = DnnModelSupport.EnsureBgr(roi.Image);

        var width = Math.Clamp(context.Parameters.GetInt("InputWidth", 1024), 16, 8192);
        var height = Math.Clamp(context.Parameters.GetInt("InputHeight", 1024), 16, 8192);
        var scale = context.Parameters.GetDouble("Scale", 1d / 255d);
        var mean = DnnModelSupport.ParseMean(context.Parameters.GetString("Mean", "0,0,0"));
        var swapRb = context.Parameters.GetBool("SwapRB", true);
        var outputName = context.Parameters.GetString("OutputName");
        var confidence = Math.Clamp(context.Parameters.GetDouble("Confidence", 0.25), 0, 1);
        var maxDetections = Math.Clamp(context.Parameters.GetInt("MaxDetections", 100), 1, 10000);
        var angleInDegrees = context.Parameters.GetBool("AngleInDegrees", false);
        var draw = context.Parameters.GetBool("Draw", true);

        context.Report(0.15, "正在加载模型");

        var model = OnnxSessionCache.Acquire(modelPath);
        (width, height) = model.ResolveInputSize(width, height);

        var input = OnnxInferenceSupport.CreateInput(bgr, width, height, scale, mean, swapRb, letterbox: true,
            out var ratio, out var padX, out var padY);

        context.Report(0.5, "正在推理");

        var outputs = model.Run(input, outputName);
        var output = OnnxModelHandle.First(outputs, outputName);
        var values = OnnxInferenceSupport.Flatten(output);
        if (values.Length < 8)
        {
            return Task.FromResult(NodeResult.Failure("旋转框模型输出数值过少，无法解析。"));
        }

        var (attributeCount, candidateCount, transposed) = ResolveShape(output, values.Length);
        if (attributeCount < 5 || candidateCount < 1)
        {
            return Task.FromResult(NodeResult.Failure("旋转框模型输出维度无法识别，期望 (1, 4+类别+角度, N)。"));
        }

        var requestedClasses = Math.Clamp(context.Parameters.GetInt("ClassCount", 1), 1, 1000);
        var hasAngle = context.Parameters.GetBool("HasAngle", true);
        var classCount = requestedClasses;

        if (attributeCount == 4 + requestedClasses + 1)
        {
            classCount = requestedClasses;
            hasAngle = true;
        }
        else if (attributeCount == 4 + requestedClasses)
        {
            classCount = requestedClasses;
            hasAngle = false;
        }
        else if (attributeCount > 4)
        {
            var possible = attributeCount - 4;
            if (hasAngle && possible > 1)
            {
                classCount = possible - 1;
            }
            else
            {
                classCount = Math.Max(1, possible);
                hasAngle = false;
            }
        }

        if (attributeCount < 4 + classCount + (hasAngle ? 1 : 0))
        {
            return Task.FromResult(NodeResult.Failure(
                $"模型输出属性数 {attributeCount} 与类别数量 {classCount} 不匹配，请调整“类别数量”参数。"));
        }

        float At(int attribute, int index)
            => transposed ? values[index * attributeCount + attribute] : values[attribute * candidateCount + index];

        context.Report(0.8, "正在解析旋转框");

        var labels = OnnxInferenceSupport.LoadLabels(context.Parameters.GetString("LabelPath"));
        var detections = new List<Detection>();

        for (var i = 0; i < candidateCount && detections.Count < maxDetections; i++)
        {
            var bestClass = 0;
            var bestScore = At(4, i);
            for (var k = 1; k < classCount; k++)
            {
                var score = At(4 + k, i);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestClass = k;
                }
            }

            if (bestScore < confidence)
            {
                continue;
            }

            var cx = (At(0, i) - padX) / ratio;
            var cy = (At(1, i) - padY) / ratio;
            var boxWidth = At(2, i) / ratio;
            var boxHeight = At(3, i) / ratio;
            var angle = hasAngle ? At(4 + classCount, i) : 0;
            if (!angleInDegrees)
            {
                angle = (float)(angle * 180d / Math.PI);
            }

            var rect = new RotatedRect(
                new Point2f((float)cx, (float)cy),
                new Size2f(Math.Max(1, boxWidth), Math.Max(1, boxHeight)),
                angle);

            var points = rect.Points()
                .Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y)))
                .ToArray();

            detections.Add(new Detection
            {
                X = cx,
                Y = cy,
                Width = boxWidth,
                Height = boxHeight,
                Angle = angle,
                Score = bestScore,
                ClassIndex = bestClass,
                Points = points
            });
        }

        detections = detections.OrderByDescending(item => item.Score).ToList();
        var annotated = bgr.Clone();
        if (draw)
        {
            foreach (var detection in detections)
            {
                var color = OnnxInferenceSupport.PaletteColor(detection.ClassIndex);
                Cv2.Polylines(annotated, new[] { detection.Points }, true, color, 2, LineTypes.AntiAlias);

                var label = $"{DnnModelSupport.AsciiLabel(OnnxInferenceSupport.LabelOf(labels, detection.ClassIndex))} {detection.Score:0.##}";
                Cv2.PutText(annotated, label, new Point(detection.Points[0].X, Math.Max(12, detection.Points[0].Y - 6)),
                    HersheyFonts.HersheyPlain, 0.7, color, 1, LineTypes.AntiAlias);
            }
        }

        var details = JsonSerializer.Serialize(detections.Select(item => new
        {
            className = OnnxInferenceSupport.LabelOf(labels, item.ClassIndex),
            classIndex = item.ClassIndex,
            score = item.Score,
            cx = item.X,
            cy = item.Y,
            width = item.Width,
            height = item.Height,
            angle = item.Angle,
            points = item.Points.Select(p => new { x = p.X, y = p.Y })
        }));

        var best = detections.FirstOrDefault();
        var passed = detections.Count > 0 ? 1d : 0d;
        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Count"] = detections.Count,
            ["BestScore"] = best?.Score ?? 0,
            ["BestAngle"] = best?.Angle ?? 0,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Count"] = (double)detections.Count,
                ["BestScore"] = best?.Score ?? 0,
                ["BestAngle"] = best?.Angle ?? 0,
                ["Detections"] = details,
                ["Passed"] = passed
            },
            payload,
            metrics));
    }

    private static (int Attributes, int Candidates, bool Transposed) ResolveShape(OnnxTensor output, int total)
    {
        if (output.Rank >= 2)
        {
            var rows = output.Size(output.Rank - 2);
            var cols = output.Size(output.Rank - 1);
            if (rows > 0 && cols > 0 && rows * cols == total)
            {
                return rows <= cols
                    ? (rows, cols, false)
                    : (cols, rows, true);
            }
        }

        return (0, 0, false);
    }

    private sealed class Detection
    {
        public double X { get; init; }

        public double Y { get; init; }

        public double Width { get; init; }

        public double Height { get; init; }

        public double Angle { get; init; }

        public double Score { get; init; }

        public int ClassIndex { get; init; }

        public Point[] Points { get; init; } = Array.Empty<Point>();
    }
}