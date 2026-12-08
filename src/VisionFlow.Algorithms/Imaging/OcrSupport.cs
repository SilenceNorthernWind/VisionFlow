using System.Diagnostics;
using System.Globalization;
using System.Text;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>一个文字区域的识别结果。Rect 已经映射到调用方期望的坐标系。</summary>
public sealed record OcrRegion(Rect Rect, string Text, double Score);

/// <summary>一次 OCR 的完整结果。</summary>
public sealed record OcrOutcome(
    string Text,
    double Score,
    IReadOnlyList<OcrRegion> Regions,
    IReadOnlyList<Rect> LocalRegions,
    IReadOnlyList<string> Errors);

/// <summary>
/// 字符识别公共能力：文字区域检测、Windows OCR、外部命令 OCR 与 ONNX 字符分类。
/// 字符识别节点与字符缺陷检测节点共用，保证两种任务的预处理和结果结构一致。
/// </summary>
public static class OcrSupport
{
    public const string ModeAuto = "自动";
    public const string ModeWindows = "Windows OCR";
    public const string ModeExternal = "外部命令";
    public const string ModeOnnx = "ONNX 字符模型";
    public const string ModePaddle = "PaddleOCR";

    public static IReadOnlyList<(string Key, string Name)> Modes { get; } = new[]
    {
        (ModeAuto, ModeAuto),
        (ModeWindows, ModeWindows),
        (ModeExternal, ModeExternal),
        (ModeOnnx, ModeOnnx),
        (ModePaddle, ModePaddle)
    };

    /// <summary>
    /// 识别图像中的文字。map 用于把 ROI 内坐标映射回原图坐标；
    /// 不传入时直接返回 ROI 内坐标。
    /// </summary>
    public static OcrOutcome Recognize(
        NodeExecutionContext context,
        Mat image,
        Func<Rect, Rect>? map = null)
    {
        var parameters = context.Parameters;
        using var gray = ToGray(image);
        var minArea = parameters.GetDouble("MinArea", 60);
        var padding = Math.Max(0, parameters.GetInt("RegionPadding", 3));
        var localRegions = DetectRegions(gray, minArea, padding);

        var mode = parameters.GetString("OcrMode", ModeAuto);
        var command = parameters.GetString("OcrCommand").Trim();
        var modelPath = parameters.GetString("ModelPath").Trim();
        var recModelPath = parameters.GetString("RecModelPath").Trim();

        if (string.Equals(mode, ModeAuto, StringComparison.OrdinalIgnoreCase))
        {
            mode = !string.IsNullOrWhiteSpace(command)
                ? ModeExternal
                : !string.IsNullOrWhiteSpace(recModelPath)
                    ? ModePaddle
                    : !string.IsNullOrWhiteSpace(modelPath)
                        ? ModeOnnx
                        : ModeWindows;
        }

        var regions = new List<OcrRegion>();
        var errors = new List<string>();

        if (string.Equals(mode, ModeExternal, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                errors.Add("已选择外部 OCR 命令，但未配置命令。");
            }
            else
            {
                var template = command.Contains("{image}", StringComparison.OrdinalIgnoreCase)
                    ? command
                    : command + " {image}";

                foreach (var region in localRegions)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    using var crop = new Mat(image, region).Clone();
                    var (text, error) = RunExternalCommand(template, crop);
                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        errors.Add(error);
                    }

                    regions.Add(new OcrRegion(map?.Invoke(region) ?? region, text.Trim(), string.IsNullOrWhiteSpace(text) ? 0 : 1));
                }
            }
        }
        else if (string.Equals(mode, ModeOnnx, StringComparison.OrdinalIgnoreCase))
        {
            var onnxRegions = RecognizeOnnx(context, gray, localRegions, modelPath, out var error);
            if (!string.IsNullOrWhiteSpace(error))
            {
                errors.Add(error);
            }

            foreach (var (rect, text, score) in onnxRegions)
            {
                regions.Add(new OcrRegion(map?.Invoke(rect) ?? rect, text, score));
            }
        }
        else if (string.Equals(mode, ModePaddle, StringComparison.OrdinalIgnoreCase))
        {
            using var bgr = image.Channels() == 3 ? image.Clone() : DnnModelSupport.EnsureBgr(image);
            var paddle = PaddleOcr.Recognize(
                bgr,
                parameters.GetString("DetModelPath").Trim(),
                parameters.GetString("ClsModelPath").Trim(),
                parameters.GetString("RecModelPath").Trim(),
                parameters.GetString("DictPath").Trim(),
                localRegions,
                parameters.GetInt("DetInputSize", 960),
                parameters.GetDouble("DetThreshold", 0.3),
                parameters.GetInt("RecInputHeight", 48),
                parameters.GetInt("RecInputWidth", 0),
                parameters.GetDouble("MinScore", 0.1),
                context,
                out var paddleError);

            if (!string.IsNullOrWhiteSpace(paddleError))
            {
                errors.Add(paddleError);
            }

            foreach (var (rect, text, score) in paddle)
            {
                regions.Add(new OcrRegion(map?.Invoke(rect) ?? rect, text, score));
            }
        }
        else
        {
            var language = parameters.GetString("Language", "自动");
            var (text, error) = RunWindowsOcr(image, language);
            if (!string.IsNullOrWhiteSpace(error))
            {
                errors.Add(error);
            }

            var score = string.IsNullOrWhiteSpace(text) ? 0 : 1;
            foreach (var region in localRegions)
            {
                regions.Add(new OcrRegion(map?.Invoke(region) ?? region, string.Empty, score));
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                regions.Add(new OcrRegion(map?.Invoke(new Rect(0, 0, image.Width, image.Height)) ?? new Rect(0, 0, image.Width, image.Height),
                    text.Trim(), 1));
            }
        }

        var meaningful = regions
            .Where(r => !string.IsNullOrWhiteSpace(r.Text))
            .GroupBy(r => r.Text, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        var fullText = string.Join("\n", meaningful.Select(r => r.Text));
        var averageScore = meaningful.Count == 0 ? 0 : meaningful.Average(r => r.Score);

        return new OcrOutcome(fullText, averageScore, regions, localRegions, errors);
    }

    /// <summary>按形态学梯度定位文字行区域。</summary>
    public static List<Rect> DetectRegions(Mat gray, double minArea = 60, int padding = 3)
    {
        using var gradient = new Mat();
        Cv2.Sobel(gray, gradient, MatType.CV_16S, 1, 0, 3);
        using var abs = new Mat();
        Cv2.ConvertScaleAbs(gradient, abs);

        using var mask = new Mat();
        Cv2.Threshold(abs, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(17, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.Dilate(mask, mask, kernel);

        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var regions = new List<Rect>();
        foreach (var contour in contours)
        {
            var rect = Cv2.BoundingRect(contour);
            if (rect.Height < 6 || rect.Width < 8) continue;
            if (rect.Width * (double)rect.Height < minArea) continue;

            var aspect = rect.Width / (double)Math.Max(1, rect.Height);
            if (aspect > 25 || aspect < 0.1) continue;
            if (rect.Height > gray.Height * 0.9) continue;

            rect.X = Math.Max(0, rect.X - padding);
            rect.Y = Math.Max(0, rect.Y - padding);
            rect.Width = Math.Min(gray.Width - rect.X, rect.Width + padding * 2);
            rect.Height = Math.Min(gray.Height - rect.Y, rect.Height + padding * 2);
            regions.Add(rect);
        }

        return regions
            .OrderBy(r => r.Y / 12)
            .ThenBy(r => r.X)
            .Take(80)
            .ToList();
    }

    /// <summary>调用外部 OCR / 条码命令，图片会写成临时 PNG 并在结束后删除。</summary>
    public static (string Text, string? Error) RunExternalCommand(string command, Mat image)
    {
        string? temp = null;
        try
        {
            temp = Path.Combine(Path.GetTempPath(), $"visionflow_ocr_{Guid.NewGuid():N}.png");
            if (!Cv2.ImWrite(temp, image))
            {
                return (string.Empty, "无法写入 OCR 临时图片");
            }

            return RunExternalCommand(command, temp);
        }
        finally
        {
            if (temp is not null)
            {
                TryDelete(temp);
            }
        }
    }

    public static (string Text, string? Error) RunExternalCommand(string command, string imagePath)
    {
        try
        {
            var expanded = command.Replace("{image}", imagePath, StringComparison.OrdinalIgnoreCase);
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + expanded,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return (string.Empty, "无法启动外部 OCR 命令");
            }

            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(20_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 忽略结束进程失败。
                }

                return (string.Empty, "外部 OCR 命令超时");
            }

            return (output, process.ExitCode == 0 ? null : error.Trim());
        }
        catch (Exception ex)
        {
            return (string.Empty, $"外部 OCR 失败：{ex.Message}");
        }
    }

    /// <summary>调用 Windows.Media.Ocr（通过 PowerShell WinRT 桥接）。</summary>
    public static (string Text, string? Error) RunWindowsOcr(Mat image, string language)
    {
        string? temp = null;
        try
        {
            temp = Path.Combine(Path.GetTempPath(), $"visionflow_ocr_{Guid.NewGuid():N}.png");
            if (!Cv2.ImWrite(temp, image))
            {
                return (string.Empty, "无法写入 Windows OCR 临时图片");
            }

            return RunWindowsOcr(temp, language);
        }
        finally
        {
            if (temp is not null)
            {
                TryDelete(temp);
            }
        }
    }

    private static (string Text, string? Error) RunWindowsOcr(string imagePath, string language)
    {
        string? scriptPath = null;
        try
        {
            var languageTag = language switch
            {
                "中文" => "zh-Hans",
                "英文" => "en-US",
                _ => "自动"
            };

            var script = BuildWindowsOcrScript();
            scriptPath = Path.Combine(Path.GetTempPath(), $"visionflow_ocr_{Guid.NewGuid():N}.ps1");
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(scriptPath);
            startInfo.ArgumentList.Add("-Path");
            startInfo.ArgumentList.Add(imagePath);
            startInfo.ArgumentList.Add("-Language");
            startInfo.ArgumentList.Add(languageTag);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return (string.Empty, "无法启动 Windows OCR（PowerShell）");
            }

            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(20_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 忽略结束进程失败。
                }

                return (string.Empty, "Windows OCR 超时");
            }

            if (process.ExitCode != 0)
            {
                var message = string.IsNullOrWhiteSpace(error) ? output : error;
                return (string.Empty, $"Windows OCR 不可用：{Truncate(message, 400)}");
            }

            var text = output.Trim();
            if (text.StartsWith("__OCR_ERROR__", StringComparison.Ordinal))
            {
                return (string.Empty, $"Windows OCR 不可用：{Truncate(text, 400)}");
            }

            return (text, null);
        }
        catch (Exception ex)
        {
            return (string.Empty, $"Windows OCR 失败：{ex.Message}");
        }
        finally
        {
            if (scriptPath is not null)
            {
                TryDelete(scriptPath);
            }
        }
    }

    /// <summary>
    /// ONNX 字符分类：按文字行分割单字，逐个缩放送模型，再按字符表还原文本。
    /// 适合 CRT/CRNN 导出的单字分类模型；整行识别模型请使用外部命令模式。
    /// </summary>
    private static List<(Rect Rect, string Text, double Score)> RecognizeOnnx(
        NodeExecutionContext context,
        Mat gray,
        IReadOnlyList<Rect> regions,
        string modelPath,
        out string? error)
    {
        error = null;
        var results = new List<(Rect, string, double)>();

        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            error = ".onnx 字符模型不存在，请在属性面板选择模型文件。";
            return results;
        }

        var charsetPath = context.Parameters.GetString("CharsetPath").Trim();
        var charset = LoadCharset(charsetPath);
        if (charset.Count == 0)
        {
            error = "字符表为空：请配置字符表文件（每行一个字符）。";
            return results;
        }

        var width = Math.Clamp(context.Parameters.GetInt("ModelInputWidth", 32), 8, 1024);
        var height = Math.Clamp(context.Parameters.GetInt("ModelInputHeight", 32), 8, 1024);
        var scale = context.Parameters.GetDouble("ModelScale", 1d / 255d);
        var mean = DnnModelSupport.ParseMean(context.Parameters.GetString("ModelMean", "0.5"));
        var blankIndex = context.Parameters.GetInt("BlankIndex", -1);
        var minCharScore = Math.Clamp(context.Parameters.GetDouble("MinCharScore", 0.2), 0, 1);

        try
        {
            var model = OnnxSessionCache.Acquire(modelPath);

            foreach (var region in regions)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var boxes = SplitCharacters(gray, region);
                var builder = new StringBuilder();
                var scores = new List<double>();

                foreach (var box in boxes.Take(64))
                {
                    if (box.Width < 2 || box.Height < 4) continue;

                    using var crop = new Mat(gray, box).Clone();
                    using var bgr = DnnModelSupport.EnsureBgr(crop);
                    var input = OnnxInputBuilder.FromBgr(bgr, width, height, scale, mean, swapRb: false,
                        letterbox: false, out _, out _, out _);
                    var outputs = model.Run(input, null);
                    if (outputs.Length == 0) continue;

                    var flat = outputs[0].Data;
                    var count = flat.Length;
                    if (count <= 0) continue;

                    var bestIndex = -1;
                    var bestScore = double.MinValue;
                    var sum = 0d;
                    for (var i = 0; i < count; i++)
                    {
                        sum += Math.Exp(flat[i]);
                    }

                    for (var i = 0; i < count; i++)
                    {
                        var probability = Math.Exp(flat[i]) / Math.Max(1e-9, sum);
                        if (probability > bestScore)
                        {
                            bestScore = probability;
                            bestIndex = i;
                        }
                    }

                    if (bestIndex < 0 || bestIndex == blankIndex || bestScore < minCharScore)
                    {
                        continue;
                    }

                    var index = bestIndex - (blankIndex >= 0 && bestIndex > blankIndex ? 1 : 0);
                    if (index >= 0 && index < charset.Count)
                    {
                        builder.Append(charset[index]);
                        scores.Add(bestScore);
                    }
                }

                if (builder.Length > 0)
                {
                    results.Add((region, builder.ToString(), scores.Average()));
                }
            }
        }
        catch (Exception ex)
        {
            error = $"ONNX 字符识别失败：{ex.Message}";
        }

        return results;
    }

    private static List<string> LoadCharset(string path)
    {
        var characters = new List<string>();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return characters;

        try
        {
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                var text = line.TrimEnd('\r', '\n');
                if (text.Length == 0) continue;
                characters.Add(text);
            }
        }
        catch
        {
            // 字符表读取失败按空表处理，由调用方给出提示。
        }

        return characters;
    }

    /// <summary>按垂直投影把一行文字切成单字框（相对输入图像坐标）。</summary>
    private static List<Rect> SplitCharacters(Mat gray, Rect region)
    {
        var boxes = new List<Rect>();
        using var bin = new Mat();
        using (var crop = new Mat(gray, region))
        {
            Cv2.Threshold(crop, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        }

        // 保证文字为白色前景。
        if (Cv2.CountNonZero(bin) > bin.Width * bin.Height / 2)
        {
            Cv2.BitwiseNot(bin, bin);
        }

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
                var width = x - start;
                if (width >= 2)
                {
                    var rect = new Rect(region.X + start, region.Y, width, region.Height);
                    boxes.Add(rect);
                }

                start = -1;
            }
        }

        if (boxes.Count == 0)
        {
            boxes.Add(region);
        }

        return boxes;
    }

    /// <summary>计算两段文本的编辑距离，用于字符缺陷判定的漏字、多字与错字统计。</summary>
    public static int Levenshtein(string actual, string expected)
    {
        var a = actual ?? string.Empty;
        var b = expected ?? string.Empty;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    /// <summary>列出不一致的字符位置，便于在缺陷结果中直接定位。</summary>
    public static List<string> DescribeDifferences(string actual, string expected, bool ignoreCase, bool ignoreWhitespace)
    {
        var a = Normalize(actual, ignoreCase, ignoreWhitespace);
        var b = Normalize(expected, ignoreCase, ignoreWhitespace);
        var differences = new List<string>();

        var length = Math.Max(a.Length, b.Length);
        for (var i = 0; i < length; i++)
        {
            var left = i < a.Length ? a[i].ToString() : string.Empty;
            var right = i < b.Length ? b[i].ToString() : string.Empty;
            if (!string.Equals(left, right, StringComparison.Ordinal))
            {
                differences.Add($"位置 {i + 1}：识别“{left}”/期望“{right}”");
            }
        }

        return differences;
    }

    public static string Normalize(string text, bool ignoreCase, bool ignoreWhitespace)
    {
        var result = text ?? string.Empty;
        if (ignoreWhitespace)
        {
            result = string.Concat(result.Where(c => !char.IsWhiteSpace(c)));
        }

        return ignoreCase ? result.ToUpperInvariant() : result;
    }

    private static Mat ToGray(Mat source)
    {
        if (source.Channels() == 1) return source.Clone();

        var gray = new Mat();
        Cv2.CvtColor(source, gray, source.Channels() == 4
            ? ColorConversionCodes.BGRA2GRAY
            : ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    private static string BuildWindowsOcrScript()
        => """
           param([string]$Path, [string]$Language)
           $ErrorActionPreference = 'Stop'
           Add-Type -AssemblyName System.Runtime.WindowsRuntime
           $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
               $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
           } | Select-Object -First 1)
           function Await($operation, $resultType) {
               $task = $asTaskGeneric.MakeGenericMethod($resultType).Invoke($null, @($operation))
               $task.Wait(-1) | Out-Null
               $task.Result
           }
           [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime] | Out-Null
           [Windows.Storage.Streams.IRandomAccessStream, Windows.Storage.Streams, ContentType = WindowsRuntime] | Out-Null
           [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType = WindowsRuntime] | Out-Null
           [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime] | Out-Null

           $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($Path)) ([Windows.Storage.StorageFile])
           $stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
           $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
           $bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])

           if ($Language -and $Language -ne '自动') {
               $lang = New-Object Windows.Globalization.Language($Language)
               $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang)
           } else {
               $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
           }

           if (-not $engine) {
               Write-Output '__OCR_ERROR__:没有可用的 OCR 语言包'
               exit 0
           }

           $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
           Write-Output $result.Text
           """;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 临时文件清理失败不影响识别结果。
        }
    }

    private static string Truncate(string text, int length)
        => string.IsNullOrEmpty(text) ? string.Empty : text.Length <= length ? text : text[..length];
}