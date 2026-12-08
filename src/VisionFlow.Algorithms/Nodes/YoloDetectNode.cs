using System.Globalization;
using System.Text;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// YOLO 目标检测 / 实例分割：加载 YOLOv5u / YOLOv8 / YOLO11 或 RF-DETR 导出的 .onnx 模型，
/// 完成预处理、推理、NMS 与标注。分割模型额外生成像素掩码（对应参考项目的
/// RunSegmentation(confidence, pixelConfedence, iou) 语义）。
/// 推理后端为 Microsoft.ML.OnnxRuntime：OpenCV DNN 的 ONNX 导入器在 DETR 类模型的
/// GridSample / LayerNormalization 算子上会原生崩溃，无法用异常防护。
/// </summary>
[AlgorithmNode("ai.yolo")]
public sealed class YoloDetectNode : AlgorithmNodeBase
{
    private const string TaskAuto = "自动";
    private const string TaskDetect = "目标检测";
    private const string TaskSegment = "实例分割";

    private const string LayoutAuto = "自动";
    private const string LayoutV5 = "YOLOv5";
    private const string LayoutV8 = "YOLOv8";
    private const string LayoutDetr = "RF-DETR";

    private static readonly float[] ImageNetMean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] ImageNetStd = { 0.229f, 0.224f, 0.225f };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "ai.yolo",
        DisplayName = "YOLO 检测 / 分割",
        Category = "AI",
        Description = "加载 YOLOv5u/YOLOv8/YOLO11/RF-DETR 的 .onnx 模型，输出标注图、检测框、置信度、类别与分割掩码。",
        Icon = "Target",
        AccentColor = "#AB47BC",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "输入图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Mask", "分割掩码", "Image", true),
            new("Count", "目标数量", "Number"),
            new("Detections", "检测结果", "Text"),
            new("Classes", "类别汇总", "Text"),
            new("Segments", "分割结果", "Text", true),
            new("MaxConfidence", "最高置信度", "Number"),
            new("MaskArea", "掩码像素数", "Number"),
            new("TaskType", "模型任务", "Text"),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.OnnxModel("ModelPath", "YOLO .onnx 模型", "选择 YOLOv5u/YOLOv8/YOLO11/RF-DETR 导出的 .onnx 模型。"),
            ParameterDefinition.Integer("InputSize", "输入尺寸", 640, 32, 4096, 32, "px",
                "模型输入为固定尺寸时以模型为准，此项只在模型使用动态尺寸时生效。"),
            ParameterDefinition.Number("Confidence", "置信度阈值", 0.25, 0.01, 0.99, 0.01),
            ParameterDefinition.Number("NmsThreshold", "IoU / NMS 阈值", 0.45, 0.01, 0.99, 0.01),
            ParameterDefinition.Number("PixelConfidence", "掩码像素阈值", 0.5, 0.05, 0.95, 0.05,
                null, "仅分割模型使用，对应参考项目的 pixelConfedence。"),
            ParameterDefinition.Number("MaskAlpha", "掩码透明度", 0.45, 0.05, 1, 0.05),
            ParameterDefinition.Choice("Task", "模型任务", new[] { TaskAuto, TaskDetect, TaskSegment }, TaskAuto),
            ParameterDefinition.Choice("Layout", "输出布局", new[] { LayoutAuto, LayoutV5, LayoutV8, LayoutDetr }, LayoutAuto,
                "自动识别失败时可手动指定。RF-DETR 输出两路张量（dets + labels）。"),
            ParameterDefinition.File("ClassNamesPath", "类别名称文件", "文本文件|*.txt;*.names|所有文件|*.*", "可选，每行一个类别名（如 coco.names）。"),
            ParameterDefinition.Text("ClassNames", "类别名称", string.Empty, "没有类别文件时可用逗号分隔，如：person,car,dog"),
            ParameterDefinition.Integer("MaxDetections", "最多检测数", 100, 1, 1000, 1),
            ParameterDefinition.Boolean("DrawLabels", "绘制类别标签", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var modelPath = context.Parameters.GetString("ModelPath");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            return Task.FromResult(NodeResult.Failure("YOLO 模型不存在，请在属性面板中选择 .onnx 文件。", modelPath));
        }

        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);

        var confidence = Math.Clamp(context.Parameters.GetDouble("Confidence", 0.25), 0.01, 0.99);
        var nms = Math.Clamp(context.Parameters.GetDouble("NmsThreshold", 0.45), 0.01, 0.99);
        var pixelConfidence = Math.Clamp(context.Parameters.GetDouble("PixelConfidence", 0.5), 0.05, 0.95);
        var maskAlpha = Math.Clamp(context.Parameters.GetDouble("MaskAlpha", 0.45), 0.05, 1);
        var task = context.Parameters.GetString("Task", TaskAuto);
        var layout = context.Parameters.GetString("Layout", LayoutAuto);
        var maxDetections = Math.Clamp(context.Parameters.GetInt("MaxDetections", 100), 1, 1000);
        var drawLabels = context.Parameters.GetBool("DrawLabels", true);
        var classNames = LoadClassNames(context);

        context.Report(0.1, "正在准备图像");
        using var bgr = DnnModelSupport.EnsureBgr(roi.Image);

        var model = OnnxSessionCache.Acquire(modelPath);
        var requested = Math.Clamp(context.Parameters.GetInt("InputSize", 640), 32, 4096);
        var (inputWidth, inputHeight) = model.ResolveInputSize(requested, requested);

        context.Report(0.3, "正在推理");
        var outputs = model.Run(BuildInput(bgr, model, layout, inputWidth, inputHeight), null);
        if (outputs.Length == 0)
        {
            return Task.FromResult(NodeResult.Failure("模型没有返回任何输出张量。"));
        }

        var parsed = Parse(outputs, bgr, layout, inputWidth, inputHeight, confidence, pixelConfidence, task);
        var boxes = parsed.Boxes;
        var scores = parsed.Scores;
        var classIds = parsed.ClassIds;

        var kept = SelectIndices(boxes, scores, confidence, nms, maxDetections);
        context.Report(0.75, "正在绘制结果");

        var annotated = bgr.Clone();
        using var maskAccum = new Mat(bgr.Size(), MatType.CV_8UC1, Scalar.Black);
        var details = new StringBuilder();
        var segments = new StringBuilder();
        var classCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        var maskArea = 0;
        var maxConfidence = 0d;

        foreach (var index in kept)
        {
            var box = boxes[index];
            var score = scores[index];
            var classId = classIds[index];
            var name = classId >= 0 && classId < classNames.Count ? classNames[classId] : $"class_{classId}";
            var color = ColorFor(classId);

            classCounts[name] = classCounts.TryGetValue(name, out var current) ? current + 1 : 1;
            maxConfidence = Math.Max(maxConfidence, score);

            var boxArea = 0;
            if (parsed.Segmentation && parsed.Proto is not null && parsed.Coefficients[index] is { } coeff)
            {
                using var mask = BuildMask(parsed.Proto, coeff, parsed.MaskDim, inputWidth, inputHeight,
                    bgr.Size(), score, pixelConfidence, parsed.BoxContent);
                if (mask is not null)
                {
                    boxArea = Cv2.CountNonZero(mask);
                    maskArea += boxArea;
                    Cv2.BitwiseOr(maskAccum, mask, maskAccum);

                    using var colorLayer = new Mat(bgr.Size(), MatType.CV_8UC3, color);
                    using var blended = new Mat();
                    Cv2.AddWeighted(annotated, 1 - maskAlpha, colorLayer, maskAlpha, 0, blended);
                    blended.CopyTo(annotated, mask);
                }
            }

            Cv2.Rectangle(annotated, box, color, 2, LineTypes.AntiAlias);

            if (drawLabels)
            {
                var label = $"{DnnModelSupport.AsciiLabel(name)} {score.ToString("0.00", CultureInfo.InvariantCulture)}";
                var baseline = 0;
                var textSize = Cv2.GetTextSize(label, HersheyFonts.HersheyPlain, 0.65, 1, out baseline);
                var textTop = Math.Max(0, box.Y - textSize.Height - 6);
                Cv2.Rectangle(annotated,
                    new Rect(box.X, textTop, Math.Min(textSize.Width + 8, annotated.Width - box.X), textSize.Height + 6),
                    color,
                    -1);
                Cv2.PutText(annotated, label, new Point(box.X + 4, Math.Max(textSize.Height, box.Y - 6)),
                    HersheyFonts.HersheyPlain, 0.65, new Scalar(20, 20, 20), 1, LineTypes.AntiAlias);
            }

            // 文本输出使用原图坐标，方便与上游 ROI 对齐。
            var mapped = roi.Map(box);
            details.AppendLine(
                $"{name} {score.ToString("0.000", CultureInfo.InvariantCulture)} [{mapped.X},{mapped.Y},{mapped.Width},{mapped.Height}]");

            if (parsed.Segmentation)
            {
                segments.AppendLine(
                    $"{name} {score.ToString("0.000", CultureInfo.InvariantCulture)} maskPixels={boxArea} " +
                    $"[{mapped.X},{mapped.Y},{mapped.Width},{mapped.Height}]");
            }

            count++;
        }

        OpenCvImagePayload? maskPayload = null;
        if (parsed.Segmentation && maskArea > 0)
        {
            maskPayload = Wrap(maskAccum.Clone());
        }

        var classSummary = string.Join(", ", classCounts.Select(kv => $"{kv.Key}×{kv.Value}"));
        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Count"] = count,
            ["MaxConfidence"] = maxConfidence,
            ["Candidates"] = boxes.Count,
            ["MaskArea"] = maskArea,
            ["PixelConfidence"] = pixelConfidence
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Mask"] = maskPayload,
                ["Count"] = (double)count,
                ["Detections"] = details.ToString().TrimEnd(),
                ["Classes"] = classSummary,
                ["Segments"] = segments.ToString().TrimEnd(),
                ["MaxConfidence"] = maxConfidence,
                ["MaskArea"] = (double)maskArea,
                ["TaskType"] = parsed.Segmentation ? "segmentation" : "detection",
                ["Success"] = "true"
            },
            payload,
            metrics));
    }

    /// <summary>按模型类型构造输入张量：DETR 用 ImageNet 归一化，YOLO 只用 1/255。</summary>
    private static OnnxTensor BuildInput(Mat bgr, OnnxModelHandle model, string layout, int width, int height)
    {
        var isDetr = layout == LayoutDetr
                     || (layout == LayoutAuto && LooksLikeDetr(model));

        return isDetr
            ? OnnxInputBuilder.FromImageNet(bgr, width, height, out _, out _, out _)
            : OnnxInputBuilder.FromBgr255(bgr, width, height, swapRb: true, letterbox: true, out _, out _, out _);
    }

    /// <summary>输出两路（dets 4 列 + labels）即判定为 DETR 系列。</summary>
    private static bool LooksLikeDetr(OnnxModelHandle model)
    {
        var names = model.OutputNames;
        var hasDets = names.Any(n => n.Equals("dets", StringComparison.OrdinalIgnoreCase));
        var hasLabels = names.Any(n => n.Equals("labels", StringComparison.OrdinalIgnoreCase));
        return hasDets && hasLabels;
    }

    private static ParsedResult Parse(
        OnnxTensor[] outputs,
        Mat bgr,
        string layout,
        int inputWidth,
        int inputHeight,
        double confidence,
        double pixelConfidence,
        string task)
    {
        var useDetr = layout == LayoutDetr || (layout == LayoutAuto && IsDetrPair(outputs));
        return useDetr
            ? ParseDetr(outputs, bgr.Size(), inputWidth, inputHeight, confidence)
            : ParseYolo(outputs, bgr.Size(), layout, inputWidth, inputHeight,
                confidence, pixelConfidence, task == TaskSegment);
    }

    /// <summary>dets 为 4 列、labels 为多列的两路输出即 DETR 布局。</summary>
    private static bool IsDetrPair(OnnxTensor[] outputs)
    {
        if (outputs.Length < 2)
        {
            return false;
        }

        var box = outputs.FirstOrDefault(o => o.Rank == 3 && o.Size(2) == 4);
        var label = outputs.FirstOrDefault(o => o.Rank == 3 && o.Size(2) > 4);
        return box is not null && label is not null && box.Size(1) == label.Size(1);
    }

    /// <summary>
    /// RF-DETR 解析：dets 为归一化 cxcywh，labels 为各类原始 logits（focal loss，独立 sigmoid）。
    /// 目标数远小于查询数，最后一类为背景类。
    /// </summary>
    private static ParsedResult ParseDetr(OnnxTensor[] outputs, Size imageSize, int inputWidth, int inputHeight,
        double confidence)
    {
        var boxesTensor = outputs.FirstOrDefault(o => o.Rank == 3 && o.Size(2) == 4);
        var labelsTensor = outputs.FirstOrDefault(o => o.Rank == 3 && o.Size(2) > 4);

        if (boxesTensor is null || labelsTensor is null)
        {
            return ParsedResult.Empty();
        }

        var queries = Math.Min(boxesTensor.Size(1), labelsTensor.Size(1));
        var classTotal = labelsTensor.Size(2);

        // 最后一类为背景：RF-DETR 的 focal loss 把 no-object 作为末类建模。
        var classCount = Math.Max(1, classTotal - 1);

        var boxes = new List<Rect>();
        var scores = new List<float>();
        var classIds = new List<int>();

        // RF-DETR 的 dets 是相对 letterbox 输入图的归一化 cxcywh，
        // 需要换算回原图：先还原到输入像素，扣掉灰边，再除以缩放比。
        var scale = Math.Min(inputWidth / (double)Math.Max(1, imageSize.Width),
            inputHeight / (double)Math.Max(1, imageSize.Height));
        var padX = (inputWidth - imageSize.Width * scale) / 2d;
        var padY = (inputHeight - imageSize.Height * scale) / 2d;

        for (var q = 0; q < queries; q++)
        {
            var offset = q * classTotal;
            var bestClass = -1;
            var bestScore = 0f;

            for (var c = 0; c < classCount; c++)
            {
                var probability = Sigmoid(labelsTensor.Data[offset + c]);
                if (probability > bestScore)
                {
                    bestScore = probability;
                    bestClass = c;
                }
            }

            if (bestClass < 0 || bestScore < confidence)
            {
                continue;
            }

            var cx = boxesTensor.Data[q * 4] * inputWidth;
            var cy = boxesTensor.Data[q * 4 + 1] * inputHeight;
            var w = boxesTensor.Data[q * 4 + 2] * inputWidth;
            var h = boxesTensor.Data[q * 4 + 3] * inputHeight;

            var left = (int)Math.Round((cx - w / 2 - padX) / scale);
            var top = (int)Math.Round((cy - h / 2 - padY) / scale);
            var boxWidth = (int)Math.Round(w / scale);
            var boxHeight = (int)Math.Round(h / scale);

            left = Math.Clamp(left, 0, Math.Max(0, imageSize.Width - 1));
            top = Math.Clamp(top, 0, Math.Max(0, imageSize.Height - 1));
            boxWidth = Math.Clamp(boxWidth, 1, Math.Max(1, imageSize.Width - left));
            boxHeight = Math.Clamp(boxHeight, 1, Math.Max(1, imageSize.Height - top));

            boxes.Add(new Rect(left, top, boxWidth, boxHeight));
            scores.Add(bestScore);
            classIds.Add(bestClass);
        }

        return new ParsedResult(boxes, scores, classIds);
    }

    private static float Sigmoid(float value)
        => 1f / (1f + (float)Math.Exp(-value));

    /// <summary>YOLOv5 / YOLOv8 / YOLO11 解析，含实例分割的掩码系数与原型张量。</summary>
    private static ParsedResult ParseYolo(
        OnnxTensor[] outputs,
        Size imageSize,
        string layout,
        int inputWidth,
        int inputHeight,
        double confidence,
        double pixelConfidence,
        bool wantSegmentation)
    {
        // 分割模型的第二路输出是 4 维原型张量；DETR 已在上层排除。
        OnnxTensor? proto = outputs.FirstOrDefault(o => o.Rank == 4);
        var detection = outputs.FirstOrDefault(o => o.Rank == 3);
        if (detection is null)
        {
            return ParsedResult.Empty();
        }

        var dims = detection.Dimensions;
        int attributeCount;
        int candidateCount;
        bool attributeMajor;

        if (dims.Length == 3)
        {
            var d1 = dims[1];
            var d2 = dims[2];
            var forceV5 = layout == LayoutV5;
            var forceV8 = layout == LayoutV8;

            // YOLOv8: [1, 属性数, 候选数]；YOLOv5: [1, 候选数, 属性数]。
            // 属性数通常更小（4+类别+掩码系数），凭此判定朝向。
            var v8 = forceV8 || (!forceV5 && d1 < d2);
            attributeCount = v8 ? d1 : d2;
            candidateCount = v8 ? d2 : d1;
            attributeMajor = v8;
        }
        else
        {
            attributeCount = detection.Dimensions.Length >= 2 ? detection.Size(detection.Rank - 1) : 0;
            candidateCount = 1;
            attributeMajor = false;
        }

        if (attributeCount < 4 || candidateCount < 1)
        {
            return ParsedResult.Empty();
        }

        var hasObjectness = layout == LayoutV5
                            || (layout != LayoutV8 && candidateCount > attributeCount);

        var maskDim = proto is not null ? proto.Size(1) : 0;
        var baseAttributes = hasObjectness ? 5 : 4;
        var classCount = attributeCount - baseAttributes - maskDim;
        if (classCount < 1)
        {
            maskDim = 0;
            classCount = Math.Max(1, attributeCount - baseAttributes);
        }

        var segmentation = wantSegmentation && maskDim > 0 && proto is not null;

        // letterbox 映射：先扣掉填充偏移，再除以缩放比。
        var scale = Math.Min(inputWidth / (double)imageSize.Width, inputHeight / (double)imageSize.Height);
        var padX = (inputWidth - imageSize.Width * scale) / 2d;
        var padY = (inputHeight - imageSize.Height * scale) / 2d;

        float At(int attribute, int index)
            => attributeMajor
                ? detection.Data[attribute * candidateCount + index]
                : detection.Data[index * attributeCount + attribute];

        var boxes = new List<Rect>();
        var scores = new List<float>();
        var classIds = new List<int>();
        var coefficients = new List<float[]?>();

        for (var index = 0; index < candidateCount; index++)
        {
            float scoreValue;
            int classId;

            if (hasObjectness)
            {
                var objectness = At(4, index);
                if (objectness < confidence) continue;

                classId = 0;
                var best = 0f;
                for (var c = 0; c < classCount; c++)
                {
                    var value = At(5 + c, index);
                    if (value > best)
                    {
                        best = value;
                        classId = c;
                    }
                }

                scoreValue = objectness * best;
            }
            else
            {
                classId = 0;
                var best = 0f;
                for (var c = 0; c < classCount; c++)
                {
                    var value = At(4 + c, index);
                    if (value > best)
                    {
                        best = value;
                        classId = c;
                    }
                }

                scoreValue = best;
            }

            if (scoreValue < confidence) continue;

            var cx = (At(0, index) - padX) / scale;
            var cy = (At(1, index) - padY) / scale;
            var width = At(2, index) / scale;
            var height = At(3, index) / scale;

            var left = (int)Math.Round(cx - width / 2);
            var top = (int)Math.Round(cy - height / 2);
            var boxWidth = (int)Math.Round(width);
            var boxHeight = (int)Math.Round(height);

            left = Math.Clamp(left, 0, Math.Max(0, imageSize.Width - 1));
            top = Math.Clamp(top, 0, Math.Max(0, imageSize.Height - 1));
            boxWidth = Math.Clamp(boxWidth, 1, Math.Max(1, imageSize.Width - left));
            boxHeight = Math.Clamp(boxHeight, 1, Math.Max(1, imageSize.Height - top));

            boxes.Add(new Rect(left, top, boxWidth, boxHeight));
            scores.Add(scoreValue);
            classIds.Add(classId);

            if (segmentation)
            {
                var coeff = new float[maskDim];
                for (var k = 0; k < maskDim; k++)
                {
                    coeff[k] = At(baseAttributes + classCount + k, index);
                }

                coefficients.Add(coeff);
            }
            else
            {
                coefficients.Add(null);
            }
        }

        var content = new Rect(
            Math.Clamp((int)Math.Round(padX), 0, Math.Max(0, inputWidth - 1)),
            Math.Clamp((int)Math.Round(padY), 0, Math.Max(0, inputHeight - 1)),
            Math.Clamp((int)Math.Round(imageSize.Width * scale), 1, inputWidth),
            Math.Clamp((int)Math.Round(imageSize.Height * scale), 1, inputHeight));

        return new ParsedResult(boxes, scores, classIds)
        {
            Segmentation = segmentation,
            MaskDim = maskDim,
            Proto = proto,
            Coefficients = coefficients,
            BoxContent = content
        };
    }

    /// <summary>NMS 后按分数截断，保证最多输出 maxDetections 个目标。</summary>
    private static int[] SelectIndices(List<Rect> boxes, List<float> scores, double confidence, double nms, int maxDetections)
    {
        if (boxes.Count == 0)
        {
            return Array.Empty<int>();
        }

        CvDnn.NMSBoxes(boxes, scores, (float)confidence, (float)nms, out var kept);
        return kept
            .OrderByDescending(index => scores[index])
            .Take(maxDetections)
            .ToArray();
    }

    /// <summary>把掩码系数与原型张量相乘，得到与原图同尺寸的 0/255 掩码。</summary>
    private static Mat? BuildMask(
        OnnxTensor proto,
        float[] coefficients,
        int maskDim,
        int inputWidth,
        int inputHeight,
        Size originalSize,
        float score,
        double pixelConfidence,
        Rect content)
    {
        try
        {
            if (proto.Rank < 4 || coefficients.Length < maskDim)
            {
                return null;
            }

            var protoHeight = proto.Size(2);
            var protoWidth = proto.Size(3);
            if (protoHeight <= 0 || protoWidth <= 0 || maskDim <= 0)
            {
                return null;
            }

            using var maskFlat = new Mat(maskDim, protoHeight * protoWidth, MatType.CV_32FC1, Scalar.All(0));
            // 原型张量布局为 (1, maskDim, H, W)，逐通道累加系数 × 通道值。
            for (var k = 0; k < maskDim; k++)
            {
                var coefficient = coefficients[k];
                var baseIndex = k * protoHeight * protoWidth;
                for (var y = 0; y < protoHeight; y++)
                {
                    var rowBase = y * protoWidth;
                    for (var x = 0; x < protoWidth; x++)
                    {
                        var value = proto.Data[baseIndex + rowBase + x] * coefficient;
                        maskFlat.Set(k, rowBase + x, value);
                    }
                }
            }

            using var maskProto = maskFlat.Reshape(1, protoHeight);
            using var maskInput = new Mat();
            Cv2.Resize(maskProto, maskInput, new Size(inputWidth, inputHeight), 0, 0, InterpolationFlags.Linear);

            var safeContent = Intersect(content, new Rect(0, 0, inputWidth, inputHeight));
            if (safeContent.Width <= 0 || safeContent.Height <= 0)
            {
                return null;
            }

            using var maskContent = new Mat(maskInput, safeContent);
            using var maskOriginal = new Mat();
            Cv2.Resize(maskContent, maskOriginal, originalSize, 0, 0, InterpolationFlags.Linear);

            // 模型输出是 logits：sigmoid(x) > p 等价于 x > ln(p / (1 - p))。
            var probability = Math.Clamp(pixelConfidence, 0.01, 0.99);
            var logitThreshold = Math.Log(probability / (1 - probability));
            using var binary = new Mat();
            Cv2.Threshold(maskOriginal, binary, logitThreshold, 255, ThresholdTypes.Binary);
            binary.ConvertTo(binary, MatType.CV_8UC1);

            return binary;
        }
        catch
        {
            return null;
        }
    }

    private static Rect Intersect(Rect a, Rect b)
    {
        var x1 = Math.Max(a.X, b.X);
        var y1 = Math.Max(a.Y, b.Y);
        var x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        var y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return new Rect(x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1));
    }

    private static List<string> LoadClassNames(NodeExecutionContext context)
    {
        var path = context.Parameters.GetString("ClassNamesPath");
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                return File.ReadAllLines(path)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0)
                    .ToList();
            }
            catch
            {
                // 读取失败时退回参数中的逗号列表。
            }
        }

        var text = context.Parameters.GetString("ClassNames");
        return string.IsNullOrWhiteSpace(text)
            ? new List<string>()
            : text.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();
    }

    private static Scalar ColorFor(int classId)
    {
        var hue = (classId * 47) % 180;
        var palette = new[]
        {
            new Scalar(80, 230, 120), new Scalar(120, 200, 255), new Scalar(255, 170, 90),
            new Scalar(255, 120, 200), new Scalar(160, 220, 255), new Scalar(200, 180, 255),
            new Scalar(90, 255, 220), new Scalar(255, 210, 120)
        };
        return palette[hue % palette.Length];
    }

    /// <summary>一次解析的中间结果，掩码相关成员仅分割模型使用。</summary>
    private sealed class ParsedResult
    {
        public ParsedResult(List<Rect> boxes, List<float> scores, List<int> classIds)
        {
            Boxes = boxes;
            Scores = scores;
            ClassIds = classIds;
            Coefficients = new List<float[]?>();
        }

        public List<Rect> Boxes { get; }

        public List<float> Scores { get; }

        public List<int> ClassIds { get; }

        public bool Segmentation { get; init; }

        public int MaskDim { get; init; }

        public OnnxTensor? Proto { get; init; }

        public List<float[]?> Coefficients { get; init; }

        public Rect BoxContent { get; init; }

        public static ParsedResult Empty()
            => new(new List<Rect>(), new List<float>(), new List<int>());
    }
}
