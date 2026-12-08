using System.Text;
using OpenCvSharp;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>
/// PaddleOCR 三模型串联识别：det 定位文本框、cls 判断 180° 翻转、rec 逐行 CTC 解码。
/// 全部用 Microsoft.ML.OnnxRuntime 推理。模型来自 PP-OCRv4 / PP-OCRv3 的
/// ch_PP-OCRv4_det_infer.onnx、ch_ppocr_mobile_v2.0_cls_infer.onnx、ch_PP-OCRv4_rec_infer.onnx。
/// </summary>
public static class PaddleOcr
{
    /// <summary>字典：6623 个字符，rec 输出通道 6625 = CTC blank + 字典 + 空格。</summary>
    private static readonly Lazy<string[]> Charset = new(LoadEmbeddedCharset);

    /// <summary>PP-OCRv4 rec 的 CTC 空白类固定在第 0 列，字典从第 1 列开始映射。</summary>
    private const int BlankIndex = 0;

    /// <summary>det 模型的归一化：像素/255 后按 ImageNet 均值方差处理。</summary>
    private static readonly float[] PaddleMean = { 0.485f, 0.456f, 0.406f };

    private static readonly float[] PaddleStd = { 0.229f, 0.224f, 0.225f };

    /// <summary>cls 与 rec 的归一化：像素/255 后按 (x − 0.5) ÷ 0.5 处理，与 det 不同。</summary>
    private static readonly float[] HalfMean = { 0.5f, 0.5f, 0.5f };

    private static readonly float[] HalfStd = { 0.5f, 0.5f, 0.5f };

    /// <summary>DB 后处理的外扩比例，与 PaddleOCR 的 unclip_ratio 一致。</summary>
    private const double UnclipRatio = 1.5;

    /// <summary>cls 判定 180° 翻转的置信度阈值。</summary>
    private const float ClsThreshold = 0.9f;

    /// <summary>识别一批文字区域。detRegions 为空时退化为整图识别（更适合排版规整的字符块）。</summary>
    public static List<(Rect Rect, string Text, double Score)> Recognize(
        Mat bgr,
        string detPath,
        string clsPath,
        string recPath,
        string? dictPath,
        IReadOnlyList<Rect> regions,
        int detInputSize,
        double detThreshold,
        int recInputHeight,
        int recInputWidth,
        double minScore,
        NodeExecutionContext? context,
        out string? error)
    {
        error = null;
        var results = new List<(Rect, string, double)>();

        if (string.IsNullOrWhiteSpace(recPath) || !File.Exists(recPath))
        {
            error = "PaddleOCR 识别模型（rec）不存在，请选择 ch_PP-OCRv4_rec_infer.onnx。";
            return results;
        }

        var charset = LoadCharset(dictPath, out var charsetError);
        if (charset.Count == 0)
        {
            error = charsetError ?? "PaddleOCR 字典为空，无法解码识别结果。";
            return results;
        }

        try
        {
            var recModel = OnnxSessionCache.Acquire(recPath);

            List<Rect> boxes;
            if (!string.IsNullOrWhiteSpace(detPath) && File.Exists(detPath))
            {
                boxes = DetectBoxes(bgr, detPath, detInputSize, detThreshold, context);
            }
            else
            {
                boxes = regions.Count > 0
                    ? regions.Select(r => new Rect(r.X, r.Y, r.Width, r.Height)).ToList()
                    : new List<Rect> { new(0, 0, bgr.Width, bgr.Height) };
            }

            // 检测模型偶尔会漏掉整幅图（低对比度、文字过大或过小），
            // 此时退回文字区域或整图，避免一张图一个字都识别不出来。
            if (boxes.Count == 0)
            {
                boxes = regions.Count > 0
                    ? regions.Select(r => new Rect(r.X, r.Y, r.Width, r.Height)).ToList()
                    : new List<Rect> { new(0, 0, bgr.Width, bgr.Height) };
            }

            // 无 det 时用连通域补切，避免一行文字被当成单个字符送进 rec。
            if (string.IsNullOrWhiteSpace(detPath) || !File.Exists(detPath))
            {
                boxes = boxes.SelectMany(box => SplitBox(bgr, box)).ToList();
            }

            var hasCls = !string.IsNullOrWhiteSpace(clsPath) && File.Exists(clsPath);
            var clsModel = hasCls ? OnnxSessionCache.Acquire(clsPath) : null;

            foreach (var box in boxes)
            {
                context?.CancellationToken.ThrowIfCancellationRequested();

                var clamped = Clamp(box, bgr.Size());
                if (clamped.Width < 3 || clamped.Height < 5) continue;

                using var crop = new Mat(bgr, clamped).Clone();

                // cls：0 度 / 180 度二分类。只对竖排（高大于宽）区域启用：
                // 横排文本行若交给 cls，七段数码管、表格线等图案容易被误判成倒置。
                if (clsModel is not null && crop.Height > crop.Width)
                {
                    var angle = ClassifyOrientation(clsModel, crop);
                    if (angle == 180)
                    {
                        Cv2.Rotate(crop, crop, RotateFlags.Rotate180);
                    }
                }

                var (text, score) = RecognizeLine(recModel, crop, charset, recInputHeight, recInputWidth);
                if (string.IsNullOrWhiteSpace(text) || score < minScore) continue;

                results.Add((clamped, text, score));
            }
        }
        catch (Exception ex)
        {
            error = $"PaddleOCR 识别失败：{ex.Message}";
        }

        return results;
    }

    /// <summary>det 模型输出概率图，二值化后取连通域外接矩形，并按行排序。</summary>
    private static List<Rect> DetectBoxes(Mat bgr, string detPath, int inputSize, double threshold, NodeExecutionContext? context)
    {
        var model = OnnxSessionCache.Acquire(detPath);
        var size = Math.Clamp(inputSize, 32, 2048);

        // PP-OCR det 输入要求 32 的倍数，等比缩放后补齐。
        var ratio = Math.Min(size / (double)bgr.Width, size / (double)bgr.Height);
        var newWidth = Math.Max(32, (int)Math.Round(bgr.Width * ratio / 32) * 32);
        var newHeight = Math.Max(32, (int)Math.Round(bgr.Height * ratio / 32) * 32);

        using var resized = new Mat();
        Cv2.Resize(bgr, resized, new Size(newWidth, newHeight), 0, 0, InterpolationFlags.Linear);
        using var padded = new Mat(newHeight, newWidth, MatType.CV_8UC3, Scalar.All(0));
        resized.CopyTo(padded[new Rect(0, 0, newWidth, newHeight)]);

        var input = OnnxInputBuilder.FromBgrNormalized(padded, newWidth, newHeight, 1d / 255d,
            PaddleMean, PaddleStd, swapRb: true, letterbox: false, out _, out _, out _);

        var outputs = model.Run(input, null);
        if (outputs.Length == 0) return new List<Rect>();

        var prob = outputs[0];
        var planeWidth = prob.Size(prob.Rank - 1);
        var planeHeight = prob.Size(prob.Rank - 2);
        if (planeWidth <= 0 || planeHeight <= 0 || prob.Total < planeWidth * planeHeight)
        {
            return new List<Rect>();
        }

        using var mask = new Mat(planeHeight, planeWidth, MatType.CV_8UC1, Scalar.All(0));
        var data = prob.Data;
        var binaryThreshold = (float)Math.Clamp(threshold <= 0 ? 0.3 : threshold, 0.05, 0.95);
        for (var y = 0; y < planeHeight; y++)
        {
            var row = y * planeWidth;
            for (var x = 0; x < planeWidth; x++)
            {
                if (data[row + x] > binaryThreshold)
                {
                    mask.Set(y, x, (byte)255);
                }
            }
        }

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Dilate(mask, mask, kernel);
        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var scaleX = bgr.Width / (double)planeWidth;
        var scaleY = bgr.Height / (double)planeHeight;

        var boxes = new List<Rect>();
        foreach (var contour in contours)
        {
            var rect = Cv2.BoundingRect(contour);
            if (rect.Height < 4 || rect.Width < 4) continue;

            // DB 模型输出的是“收缩后”的文字区域：直接按外接矩形裁剪会把每个字的
            // 上下边缘、以及整行首尾字符裁掉，识别结果从第一个字开始就错。
            // 按 PaddleOCR 的 unclip 距离（面积 × ratio ÷ 周长）向外扩一圈再裁剪。
            var area = rect.Width * (double)rect.Height;
            var perimeter = 2.0 * (rect.Width + rect.Height);
            var unclip = Math.Max(2d, area * UnclipRatio / Math.Max(1d, perimeter));

            var expanded = new Rect(
                (int)Math.Floor(rect.X - unclip),
                (int)Math.Floor(rect.Y - unclip),
                (int)Math.Ceiling(rect.Width + unclip * 2),
                (int)Math.Ceiling(rect.Height + unclip * 2));

            var scaled = new Rect(
                (int)Math.Round(expanded.X * scaleX),
                (int)Math.Round(expanded.Y * scaleY),
                Math.Max(1, (int)Math.Round(expanded.Width * scaleX)),
                Math.Max(1, (int)Math.Round(expanded.Height * scaleY)));

            boxes.Add(Clamp(scaled, bgr.Size()));
        }

        return boxes
            .OrderBy(r => r.Y / Math.Max(1, r.Height))
            .ThenBy(r => r.X)
            .Take(200)
            .ToList();
    }

    /// <summary>cls 模型返回 0 或 180。</summary>
    private static int ClassifyOrientation(OnnxModelHandle model, Mat crop)
    {
        // cls 的输入固定为 48×192：先按长宽比缩放内容，右侧补黑，避免宽行被横向压扁。
        const int targetWidth = 192;
        const int targetHeight = 48;

        var ratio = crop.Height > 0 ? crop.Width / (double)crop.Height : 1;
        var contentWidth = Math.Clamp((int)Math.Ceiling(targetHeight * ratio), 8, targetWidth);

        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(contentWidth, targetHeight), 0, 0, InterpolationFlags.Linear);

        using var canvas = new Mat(targetHeight, targetWidth, MatType.CV_8UC3, Scalar.All(0));
        resized.CopyTo(canvas[new Rect(0, 0, contentWidth, targetHeight)]);

        var input = OnnxInputBuilder.FromBgrNormalized(canvas, targetWidth, targetHeight, 1d / 255d,
            HalfMean, HalfStd, swapRb: true, letterbox: false, out _, out _, out _);

        var outputs = model.Run(input, null);
        if (outputs.Length == 0) return 0;

        var data = outputs[0].Data;
        if (data.Length < 2) return 0;

        return data[1] >= ClsThreshold && data[1] > data[0] ? 180 : 0;
    }

    /// <summary>
    /// rec 模型：高度固定 48，宽度按长宽比伸缩。与 PaddleOCR 一致——
    /// 动态宽度模型按内容宽度推理，固定宽度模型右侧补黑；不能把整行横向压扁，
    /// 否则字间距和笔画比例改变，识别结果会整体偏移（尤其是行首字符）。
    /// </summary>
    private static (string Text, double Score) RecognizeLine(
        OnnxModelHandle model,
        Mat crop,
        IReadOnlyList<string> charset,
        int inputHeight,
        int inputWidth)
    {
        var height = model.InputHeight > 0
            ? model.InputHeight
            : Math.Clamp(inputHeight <= 0 ? 48 : inputHeight, 16, 128);

        var ratio = crop.Height > 0 ? crop.Width / (double)crop.Height : 1;
        var naturalWidth = Math.Max(8, (int)Math.Ceiling(height * ratio));

        var maxWidth = Math.Clamp(inputWidth, 0, 4096);
        var contentWidth = maxWidth > 0 ? Math.Min(naturalWidth, maxWidth) : naturalWidth;
        contentWidth = Math.Max(8, contentWidth);

        // 模型声明了固定宽度时按固定宽度补黑；动态宽度时按 8 对齐，减少 shape 抖动。
        var targetWidth = model.InputWidth > 0
            ? model.InputWidth
            : Math.Max(8, (int)Math.Ceiling(contentWidth / 8d) * 8);

        if (contentWidth > targetWidth)
        {
            contentWidth = targetWidth;
        }

        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(contentWidth, height), 0, 0, InterpolationFlags.Linear);

        using var canvas = new Mat(height, targetWidth, MatType.CV_8UC3, Scalar.All(0));
        resized.CopyTo(canvas[new Rect(0, 0, contentWidth, height)]);

        var input = OnnxInputBuilder.FromBgrNormalized(canvas, targetWidth, height, 1d / 255d,
            HalfMean, HalfStd, swapRb: true, letterbox: false, out _, out _, out _);

        var outputs = model.Run(input, null);
        if (outputs.Length == 0) return (string.Empty, 0);

        var output = outputs[0];
        if (output.Rank < 3) return (string.Empty, 0);

        var steps = output.Size(output.Rank - 2);
        var classes = output.Size(output.Rank - 1);
        if (steps <= 0 || classes <= 0) return (string.Empty, 0);

        var builder = new StringBuilder();
        var scores = new List<double>();
        var previous = -1;

        for (var t = 0; t < steps; t++)
        {
            var offset = t * classes;
            var bestIndex = 0;
            var bestScore = output.Data[offset];

            for (var c = 1; c < classes; c++)
            {
                var value = output.Data[offset + c];
                if (value > bestScore)
                {
                    bestScore = value;
                    bestIndex = c;
                }
            }

            // CTC：第 0 列为空白类，重复字符合并。
            if (bestIndex == BlankIndex)
            {
                previous = bestIndex;
                continue;
            }

            if (bestIndex == previous)
            {
                continue;
            }

            previous = bestIndex;
            // 字典索引 = 输出列号 - 1（因为第 0 列是 blank）。
            // 训练时 use_space_char=True，最后一列（字典长度 + 1）是空格。
            var charsetIndex = bestIndex - 1;
            if (charsetIndex == charset.Count)
            {
                builder.Append(' ');
                scores.Add(bestScore);
            }
            else if (charsetIndex >= 0 && charsetIndex < charset.Count)
            {
                builder.Append(charset[charsetIndex]);
                scores.Add(bestScore);
            }
        }

        var text = builder.ToString().TrimEnd();
        var average = scores.Count > 0 ? scores.Average() : 0;
        return (text, average);
    }

    /// <summary>没有 det 模型时按垂直投影切分一行文字。</summary>
    private static IEnumerable<Rect> SplitBox(Mat bgr, Rect region)
    {
        using var gray = bgr.Channels() == 1 ? bgr.Clone() : new Mat();
        if (bgr.Channels() != 1)
        {
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        }

        using var bin = new Mat();
        using (var crop = new Mat(gray, Clamp(region, bgr.Size())))
        {
            Cv2.Threshold(crop, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        }

        var boxes = new List<Rect>();
        var columnInk = new int[bin.Width];
        for (var x = 0; x < bin.Width; x++)
        {
            var count = 0;
            for (var y = 0; y < bin.Height; y++)
            {
                if (bin.At<byte>(y, x) > 0) count++;
            }

            columnInk[x] = count;
        }

        var threshold = Math.Max(1, bin.Height / 20);
        var start = -1;
        for (var x = 0; x <= bin.Width; x++)
        {
            var ink = x < bin.Width && columnInk[x] >= threshold;
            if (ink && start < 0)
            {
                start = x;
            }
            else if (!ink && start >= 0)
            {
                if (x - start >= 2)
                {
                    boxes.Add(new Rect(region.X + start, region.Y, x - start, region.Height));
                }

                start = -1;
            }
        }

        return boxes.Count > 0 ? boxes : new List<Rect> { region };
    }

    /// <summary>字典：优先使用用户指定的文件，否则用内置 ppocr_keys_v1。</summary>
    public static List<string> LoadCharset(string? path, out string? error)
    {
        error = null;

        if (!string.IsNullOrWhiteSpace(path))
        {
            if (!File.Exists(path))
            {
                error = $"字典文件不存在：{path}";
                return new List<string>();
            }

            try
            {
                return ReadCharset(File.ReadAllLines(path, Encoding.UTF8));
            }
            catch (Exception ex)
            {
                error = $"读取字典失败：{ex.Message}";
                return new List<string>();
            }
        }

        return Charset.Value.ToList();
    }

    private static string[] LoadEmbeddedCharset()
    {
        var assembly = typeof(PaddleOcr).Assembly;
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("ppocr_keys_v1.txt", StringComparison.OrdinalIgnoreCase));

        if (name is null)
        {
            return Array.Empty<string>();
        }

        using var stream = assembly.GetManifestResourceStream(name);
        if (stream is null)
        {
            return Array.Empty<string>();
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return ReadCharset(lines).ToArray();
    }

    private static List<string> ReadCharset(IEnumerable<string> lines)
    {
        var characters = new List<string>();
        foreach (var line in lines)
        {
            var text = line.TrimEnd('\r', '\n');
            if (text.Length == 0) continue;
            characters.Add(text);
        }

        return characters;
    }

    private static Rect Clamp(Rect rect, Size size)
    {
        rect.X = Math.Clamp(rect.X, 0, Math.Max(0, size.Width - 1));
        rect.Y = Math.Clamp(rect.Y, 0, Math.Max(0, size.Height - 1));
        rect.Width = Math.Clamp(rect.Width, 1, Math.Max(1, size.Width - rect.X));
        rect.Height = Math.Clamp(rect.Height, 1, Math.Max(1, size.Height - rect.Y));
        return rect;
    }
}
