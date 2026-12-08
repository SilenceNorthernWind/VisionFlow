using System.Runtime.InteropServices;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using VisionFlow.Algorithms.Imaging;

namespace VisionFlow.Algorithms.Annotation;

/// <summary>letterbox 坐标回映射：输入图坐标 ↔ 原图坐标。</summary>
public readonly struct LetterboxMapper
{
    public LetterboxMapper(Size imageSize, int inputWidth, int inputHeight)
    {
        ImageSize = imageSize;
        InputWidth = inputWidth;
        InputHeight = inputHeight;
        Scale = Math.Min(
            inputWidth / (double)Math.Max(1, imageSize.Width),
            inputHeight / (double)Math.Max(1, imageSize.Height));
        if (Scale <= 0) Scale = 1;
        PadX = (inputWidth - imageSize.Width * Scale) / 2d;
        PadY = (inputHeight - imageSize.Height * Scale) / 2d;
    }

    public Size ImageSize { get; }

    public int InputWidth { get; }

    public int InputHeight { get; }

    public double Scale { get; }

    public double PadX { get; }

    public double PadY { get; }

    /// <summary>模型输入像素坐标 → 原图像素坐标。</summary>
    public Point ToOriginal(double x, double y)
        => new(
            (int)Math.Round((x - PadX) / Scale),
            (int)Math.Round((y - PadY) / Scale));

    /// <summary>模型输入的 cxcywh（像素）→ 原图轴对齐矩形。</summary>
    public Rect ToOriginal(double centerX, double centerY, double width, double height)
    {
        var left = (int)Math.Round((centerX - width / 2 - PadX) / Scale);
        var top = (int)Math.Round((centerY - height / 2 - PadY) / Scale);
        var boxWidth = (int)Math.Round(width / Scale);
        var boxHeight = (int)Math.Round(height / Scale);

        left = Math.Clamp(left, 0, Math.Max(0, ImageSize.Width - 1));
        top = Math.Clamp(top, 0, Math.Max(0, ImageSize.Height - 1));
        boxWidth = Math.Clamp(boxWidth, 1, Math.Max(1, ImageSize.Width - left));
        boxHeight = Math.Clamp(boxHeight, 1, Math.Max(1, ImageSize.Height - top));
        return new Rect(left, top, boxWidth, boxHeight);
    }

    /// <summary>letterbox 后图像内容所在区域（已裁掉灰边）。</summary>
    public Rect ContentRect
    {
        get
        {
            var width = Math.Clamp((int)Math.Round(ImageSize.Width * Scale), 1, InputWidth);
            var height = Math.Clamp((int)Math.Round(ImageSize.Height * Scale), 1, InputHeight);
            var x = Math.Clamp((int)Math.Round(PadX), 0, Math.Max(0, InputWidth - 1));
            var y = Math.Clamp((int)Math.Round(PadY), 0, Math.Max(0, InputHeight - 1));
            return new Rect(x, y, width, height);
        }
    }
}

/// <summary>一次粗检的结果与诊断信息；TopScore 为过滤阈值前的最高原始分数。</summary>
public sealed record YoloPredictionResult(
    IReadOnlyList<AnnotationDetection> Detections,
    float TopScore,
    string LayoutName,
    IReadOnlyList<string> ClassNames);

/// <summary>
/// 自动标注的粗检器：复用 ONNX 运行时会话，但保留每个实例的独立掩码与多边形，
/// 而不像工作流节点那样把掩码累加为一张图。支持 YOLOv5u/YOLOv8/YOLO11 与 RF-DETR。
/// </summary>
public static class YoloPredictor
{
    /// <summary>对整幅 BGR 原图执行推理，返回原图坐标下的实例列表。</summary>
    public static IReadOnlyList<AnnotationDetection> Predict(
        Mat bgr,
        AnnotationInferenceOptions options,
        CancellationToken cancellationToken = default)
        => Predict(bgr, options, null, cancellationToken);

    /// <summary>
    /// 使用调用方持有的模型句柄推理。批量标注时在循环外获取一次，
    /// 避免弱引用缓存被 GC 回收后每张图都重新创建 ONNX 会话。
    /// </summary>
    public static IReadOnlyList<AnnotationDetection> Predict(
        Mat bgr,
        AnnotationInferenceOptions options,
        OnnxModelHandle? model,
        CancellationToken cancellationToken = default)
        => PredictDetailed(bgr, options, model, cancellationToken).Detections;

    /// <summary>与 <see cref="Predict(Mat,AnnotationInferenceOptions,OnnxModelHandle?,CancellationToken)"/>
    /// 相同，但额外返回布局、类别名与最高原始分数，供界面解释“为什么没有结果”。</summary>
    public static YoloPredictionResult PredictDetailed(
        Mat bgr,
        AnnotationInferenceOptions options,
        OnnxModelHandle? model,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.ModelPath) || !File.Exists(options.ModelPath))
        {
            throw new FileNotFoundException("粗检模型文件不存在。", options.ModelPath);
        }

        using var source = DnnModelSupport.EnsureBgr(bgr);
        model ??= OnnxSessionCache.Acquire(options.ModelPath);
        var requested = Math.Clamp(options.InputSize, 32, 4096);
        var (inputWidth, inputHeight) = model.ResolveInputSize(requested, requested);

        var isDetr = options.Layout == AnnotationModelLayout.Detr
                     || (options.Layout == AnnotationModelLayout.Auto && LooksLikeDetr(model));

        var input = isDetr
            ? OnnxInputBuilder.FromImageNet(source, inputWidth, inputHeight, out _, out _, out _)
            : OnnxInputBuilder.FromBgr255(source, inputWidth, inputHeight, swapRb: true, letterbox: true,
                out _, out _, out _);

        cancellationToken.ThrowIfCancellationRequested();
        var outputs = model.Run(input, null);
        if (outputs.Length == 0)
        {
            return new YoloPredictionResult(Array.Empty<AnnotationDetection>(), 0f,
                isDetr ? "DETR" : "YOLO", model.ClassNames);
        }

        var mapper = new LetterboxMapper(source.Size(), inputWidth, inputHeight);
        var confidence = Math.Clamp(options.Confidence, 0.01, 0.99);
        var nms = Math.Clamp(options.NmsThreshold, 0.01, 0.99);
        var maxDetections = Math.Clamp(options.MaxDetections, 1, 1000);
        var pixelConfidence = Math.Clamp(options.PixelConfidence, 0.05, 0.95);

        if (isDetr)
        {
            var detr = ParseDetr(outputs, mapper, confidence, maxDetections);
            return new YoloPredictionResult(detr.Detections, detr.TopScore, "DETR", model.ClassNames);
        }

        var parsed = ParseYolo(outputs, mapper, options.Layout, confidence, nms, maxDetections,
            pixelConfidence, options.Task, model);
        return new YoloPredictionResult(parsed.Detections, parsed.TopScore, parsed.LayoutName, model.ClassNames);
    }

    /// <summary>输出两路 dets(4列) + labels 即判定为 RF-DETR。</summary>
    public static bool IsDetrPair(IReadOnlyList<OnnxTensor> outputs)
    {
        if (outputs.Count < 2) return false;

        var box = outputs.FirstOrDefault(o => o.Rank == 3 && o.Size(2) == 4);
        var label = outputs.FirstOrDefault(o => o.Rank == 3 && o.Size(2) > 4);
        return box is not null && label is not null && box.Size(1) == label.Size(1);
    }

    private static bool LooksLikeDetr(OnnxModelHandle model)
    {
        var names = model.OutputNames;
        return names.Any(n => n.Equals("dets", StringComparison.OrdinalIgnoreCase))
               && names.Any(n => n.Equals("labels", StringComparison.OrdinalIgnoreCase));
    }

    private static ParsedDetections ParseDetr(
        OnnxTensor[] outputs,
        LetterboxMapper mapper,
        double confidence,
        int maxDetections)
    {
        var boxesTensor = outputs.FirstOrDefault(o => o.Rank == 3 && o.Size(2) == 4);
        var labelsTensor = outputs.FirstOrDefault(o => o.Rank == 3 && o.Size(2) > 4);
        if (boxesTensor is null || labelsTensor is null)
        {
            return new ParsedDetections(Array.Empty<AnnotationDetection>(), 0f, "DETR");
        }

        var queries = Math.Min(boxesTensor.Size(1), labelsTensor.Size(1));
        var classTotal = labelsTensor.Size(2);
        var classCount = Math.Max(1, classTotal - 1); // 末类为背景。

        var result = new List<AnnotationDetection>();
        var topScore = 0f;
        for (var q = 0; q < queries && result.Count < maxDetections; q++)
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

            if (bestScore > topScore) topScore = bestScore;
            if (bestClass < 0 || bestScore < confidence) continue;

            var centerX = boxesTensor.Data[q * 4] * mapper.InputWidth;
            var centerY = boxesTensor.Data[q * 4 + 1] * mapper.InputHeight;
            var width = boxesTensor.Data[q * 4 + 2] * mapper.InputWidth;
            var height = boxesTensor.Data[q * 4 + 3] * mapper.InputHeight;
            var box = mapper.ToOriginal(centerX, centerY, width, height);

            result.Add(new AnnotationDetection
            {
                ClassId = bestClass,
                Score = bestScore,
                Box = box,
                Polygon = MaskGeometry.RectanglePolygon(box)
            });
        }

        return new ParsedDetections(result, topScore, "DETR");
    }

    private static ParsedDetections ParseYolo(
        OnnxTensor[] outputs,
        LetterboxMapper mapper,
        AnnotationModelLayout layout,
        double confidence,
        double nms,
        int maxDetections,
        double pixelConfidence,
        AnnotationModelTask task,
        OnnxModelHandle? model)
    {
        var proto = outputs.FirstOrDefault(o => o.Rank == 4);
        var detection = outputs.FirstOrDefault(o => o.Rank == 3);
        if (detection is null)
        {
            return new ParsedDetections(Array.Empty<AnnotationDetection>(), 0f, "YOLO");
        }

        var maskDim = proto is not null ? proto.Size(1) : 0;
        var shape = ResolveOutputShape(detection, maskDim, layout, model);

        if (shape.End2End)
        {
            return ParseEnd2End(detection, mapper, confidence, maxDetections, shape);
        }

        var attributeCount = shape.AttributeCount;
        var candidateCount = shape.CandidateCount;
        if (attributeCount < 4 || candidateCount < 1)
        {
            return new ParsedDetections(Array.Empty<AnnotationDetection>(), 0f, shape.LayoutName);
        }

        var baseAttributes = shape.HasObjectness ? 5 : 4;
        var classCount = attributeCount - baseAttributes - maskDim;
        if (classCount < 1)
        {
            maskDim = 0;
            classCount = Math.Max(1, attributeCount - baseAttributes);
        }

        var segmentation = task != AnnotationModelTask.Detect && maskDim > 0 && proto is not null;

        float At(int attribute, int index)
            => shape.AttributeMajor
                ? detection.Data[attribute * candidateCount + index]
                : detection.Data[index * attributeCount + attribute];

        var candidates = new List<Candidate>();
        var boxes = new List<Rect>();
        var scores = new List<float>();
        var topScore = 0f;

        for (var index = 0; index < candidateCount; index++)
        {
            float scoreValue;
            int classId;

            if (shape.HasObjectness)
            {
                var objectness = At(4, index);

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

            if (scoreValue > topScore) topScore = scoreValue;
            if (scoreValue < confidence) continue;

            var centerX = At(0, index);
            var centerY = At(1, index);
            var width = At(2, index);
            var height = At(3, index);
            if (!float.IsFinite(centerX) || !float.IsFinite(centerY)
                || !float.IsFinite(width) || !float.IsFinite(height)
                || width <= 0 || height <= 0)
            {
                continue;
            }

            var box = mapper.ToOriginal(centerX, centerY, width, height);
            if (box.Width < 1 || box.Height < 1) continue;

            float[]? coefficients = null;
            if (segmentation)
            {
                coefficients = new float[maskDim];
                for (var k = 0; k < maskDim; k++)
                {
                    coefficients[k] = At(baseAttributes + classCount + k, index);
                }
            }

            boxes.Add(box);
            scores.Add(scoreValue);
            candidates.Add(new Candidate(box, scoreValue, classId, coefficients));
        }

        if (candidates.Count == 0)
        {
            return new ParsedDetections(Array.Empty<AnnotationDetection>(), topScore, shape.LayoutName);
        }

        CvDnn.NMSBoxes(boxes, scores, (float)confidence, (float)nms, out var kept);
        var chosen = kept
            .OrderByDescending(index => scores[index])
            .Take(maxDetections)
            .ToArray();

        var result = new List<AnnotationDetection>(chosen.Length);
        var content = mapper.ContentRect;

        foreach (var index in chosen)
        {
            var candidate = candidates[index];
            var detectionResult = new AnnotationDetection
            {
                ClassId = candidate.ClassId,
                Score = candidate.Score,
                Box = candidate.Box,
                Polygon = MaskGeometry.RectanglePolygon(candidate.Box)
            };

            if (segmentation && candidate.Coefficients is not null && proto is not null)
            {
                var mask = BuildInstanceMask(proto, candidate.Coefficients, maskDim, mapper, content, pixelConfidence);
                if (mask is not null)
                {
                    var polygon = MaskGeometry.MaskToPolygon(mask);
                    if (polygon.Count >= 3)
                    {
                        detectionResult.Polygon = polygon;
                        detectionResult.Mask = mask;
                    }
                    else
                    {
                        mask.Dispose();
                    }
                }
            }

            result.Add(detectionResult);
        }

        return new ParsedDetections(result, topScore, shape.LayoutName);
    }

    /// <summary>
    /// 判断输出布局。优先使用 ONNX 元数据里的类别数：<c>4 + nc</c> 为 YOLOv8/11，
    /// <c>5 + nc</c> 为 YOLOv5；元数据缺失时按 YOLOv8 处理，避免把 v8 误当 v5
    /// （后者会把第一个类别分数当 objectness，导致全部候选被过滤）。
    /// </summary>
    private static YoloOutputShape ResolveOutputShape(
        OnnxTensor detection,
        int maskDim,
        AnnotationModelLayout layout,
        OnnxModelHandle? model)
    {
        var dims = detection.Dimensions;
        bool attributeMajor;
        int attributeCount;
        int candidateCount;

        if (dims.Length == 3)
        {
            var d1 = dims[1];
            var d2 = dims[2];
            attributeMajor = d1 < d2;
            attributeCount = attributeMajor ? d1 : d2;
            candidateCount = attributeMajor ? d2 : d1;
        }
        else
        {
            attributeMajor = false;
            attributeCount = detection.Size(dims.Length - 1);
            candidateCount = 1;
        }

        // 内置 NMS 的输出固定为 6 个属性：xyxy + score + class。
        // Ultralytics 直接写出 end2end 元数据；旧模型则用 [1,300,6] 这类“候选很少”的形状兜底。
        var end2End = dims.Length == 3 && attributeCount == 6
                      && (model?.End2End == true || (!attributeMajor && candidateCount <= 1000));
        if (end2End)
        {
            return new YoloOutputShape(attributeMajor, attributeCount, candidateCount, false, true, "YOLO-NMS");
        }

        var classCount = model?.ClassNames.Count ?? 0;
        bool? inferred = null;
        if (classCount > 0)
        {
            if (attributeCount == 4 + classCount + maskDim) inferred = false;
            else if (attributeCount == 5 + classCount + maskDim) inferred = true;
        }

        var hasObjectness = inferred ?? (layout switch
        {
            AnnotationModelLayout.YoloV5 => true,
            AnnotationModelLayout.YoloV8 => false,
            _ => false
        });

        return new YoloOutputShape(attributeMajor, attributeCount, candidateCount, hasObjectness,
            false, hasObjectness ? "YOLOv5" : "YOLOv8");
    }

    /// <summary>解析内置 NMS 的输出：每行 xyxy、score、class，坐标可能是像素或 0-1 归一化。</summary>
    private static ParsedDetections ParseEnd2End(
        OnnxTensor detection,
        LetterboxMapper mapper,
        double confidence,
        int maxDetections,
        YoloOutputShape shape)
    {
        var attributeCount = shape.AttributeCount;
        var candidateCount = shape.CandidateCount;

        float At(int attribute, int index)
            => shape.AttributeMajor
                ? detection.Data[attribute * candidateCount + index]
                : detection.Data[index * attributeCount + attribute];

        var maxCoordinate = 0f;
        for (var index = 0; index < candidateCount; index++)
        {
            for (var attribute = 0; attribute < 4; attribute++)
            {
                var value = Math.Abs(At(attribute, index));
                if (value > maxCoordinate) maxCoordinate = value;
            }
        }

        var normalized = maxCoordinate > 0 && maxCoordinate <= 2f;
        var scaleX = normalized ? mapper.InputWidth : 1d;
        var scaleY = normalized ? mapper.InputHeight : 1d;

        var result = new List<AnnotationDetection>();
        var topScore = 0f;

        for (var index = 0; index < candidateCount && result.Count < maxDetections; index++)
        {
            var score = At(4, index);
            if (score > topScore) topScore = score;
            if (score < confidence) continue;

            var x1 = At(0, index) * scaleX;
            var y1 = At(1, index) * scaleY;
            var x2 = At(2, index) * scaleX;
            var y2 = At(3, index) * scaleY;
            if (!double.IsFinite(x1) || !double.IsFinite(y1)
                || !double.IsFinite(x2) || !double.IsFinite(y2))
            {
                continue;
            }

            var classId = (int)Math.Round(At(5, index));
            if (classId < 0) continue;

            var left = Math.Min(x1, x2);
            var top = Math.Min(y1, y2);
            var width = Math.Abs(x2 - x1);
            var height = Math.Abs(y2 - y1);
            if (width < 1 || height < 1) continue;

            var box = mapper.ToOriginal(left + width / 2, top + height / 2, width, height);
            result.Add(new AnnotationDetection
            {
                ClassId = classId,
                Score = score,
                Box = box,
                Polygon = MaskGeometry.RectanglePolygon(box)
            });
        }

        return new ParsedDetections(result, topScore, shape.LayoutName);
    }

    /// <summary>
    /// 单实例掩码解码：掩码系数 × 原型张量 → 输入尺寸 → 裁掉 letterbox 灰边 → 原图尺寸 → 二值化。
    /// 整个过程保持 float 并只做一次缩放，减少量化误差。
    /// </summary>
    private static Mat? BuildInstanceMask(
        OnnxTensor proto,
        float[] coefficients,
        int maskDim,
        LetterboxMapper mapper,
        Rect content,
        double pixelConfidence)
    {
        try
        {
            if (proto.Rank < 4 || coefficients.Length < maskDim || maskDim <= 0) return null;

            var protoHeight = proto.Size(2);
            var protoWidth = proto.Size(3);
            var plane = protoHeight * protoWidth;
            if (plane <= 0) return null;

            var accumulator = new float[plane];
            for (var k = 0; k < maskDim; k++)
            {
                var coefficient = coefficients[k];
                var baseIndex = k * plane;
                for (var i = 0; i < plane; i++)
                {
                    accumulator[i] += proto.Data[baseIndex + i] * coefficient;
                }
            }

            using var protoMat = new Mat(protoHeight, protoWidth, MatType.CV_32FC1);
            Marshal.Copy(accumulator, 0, protoMat.Data, plane);

            using var toInput = new Mat();
            Cv2.Resize(protoMat, toInput, new Size(mapper.InputWidth, mapper.InputHeight), 0, 0,
                InterpolationFlags.Linear);

            var safe = Intersect(content, new Rect(0, 0, mapper.InputWidth, mapper.InputHeight));
            if (safe.Width <= 0 || safe.Height <= 0) return null;

            using var cropped = new Mat(toInput, safe);
            using var toOriginal = new Mat();
            Cv2.Resize(cropped, toOriginal, mapper.ImageSize, 0, 0, InterpolationFlags.Linear);

            // 模型输出为 logits：sigmoid(x) > p 等价于 x > ln(p / (1 - p))。
            var probability = Math.Clamp(pixelConfidence, 0.01, 0.99);
            var threshold = Math.Log(probability / (1 - probability));

            using var thresholded = new Mat();
            Cv2.Threshold(toOriginal, thresholded, threshold, 255, ThresholdTypes.Binary);

            var binary = new Mat();
            thresholded.ConvertTo(binary, MatType.CV_8UC1);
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

    private static float Sigmoid(float value)
        => 1f / (1f + (float)Math.Exp(-value));

    private readonly record struct Candidate(Rect Box, float Score, int ClassId, float[]? Coefficients);

    private readonly record struct ParsedDetections(
        IReadOnlyList<AnnotationDetection> Detections,
        float TopScore,
        string LayoutName);

    private readonly record struct YoloOutputShape(
        bool AttributeMajor,
        int AttributeCount,
        int CandidateCount,
        bool HasObjectness,
        bool End2End,
        string LayoutName);
}
