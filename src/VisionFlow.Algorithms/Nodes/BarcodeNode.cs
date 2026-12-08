using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;
using ZXing;
using ZXing.Common;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 条码 / 二维码识别：使用 ZXing.Net 解码二维码、DataMatrix 与常见一维条码（支持多码），
/// 也可追加外部命令（如 zbarimg）补充识别。输出内容、位置与置信度。
/// </summary>
[AlgorithmNode("vision.barcode")]
public sealed class BarcodeNode : AlgorithmNodeBase
{
    private sealed record CodeResult(string Text, string Kind, Point2f[] Points, double Score)
    {
        public double CenterX => Points.Length == 0 ? 0 : Points.Average(p => p.X);
        public double CenterY => Points.Length == 0 ? 0 : Points.Average(p => p.Y);
    }

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.barcode",
        DisplayName = "条码/二维码",
        Category = "识别",
        Description = "识别 QR 二维码、DataMatrix 与常见一维条码，支持同图多码；输出内容、位置与置信度，便于标签核验。",
        Icon = "QrcodeScan",
        AccentColor = "#5E35B1",
        SupportsRoi = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Text", "识别内容", "Text"),
            new("Count", "条码数量", "Number"),
            new("Codes", "条码明细", "Text"),
            new("Passed", "是否识别到", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("Mode", "识别模式",
                new[] { "自动", "仅二维码", "仅一维码", "仅外部命令" }, "自动"),
            ParameterDefinition.Choice("Formats", "码制",
                new[] { "常用", "二维码", "一维码", "全部" }, "常用",
                "常用包含 QR、DataMatrix、Code128、Code39、EAN13、ITF；全部额外包含 PDF417、Aztec 等。"),
            ParameterDefinition.Boolean("Multi", "多码检测", true, "同一图像中识别多个条码。"),
            ParameterDefinition.Text("ExternalCommand", "外部条码命令", "",
                "可选。支持 {image}，标准输出的每一行作为一条结果，例如：zbarimg --quiet --raw {image}"),
            ParameterDefinition.Boolean("TrySingle", "单码兜底", true, "多码检测失败时再尝试一次单码检测。"),
            ParameterDefinition.Number("MinScore", "最低置信度", 0.1, 0, 1, 0.01),
            ParameterDefinition.Boolean("Draw", "绘制结果", true)
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        var bgr = EnsureBgr(roi.Image);
        var mode = context.Parameters.GetString("Mode", "自动");
        var command = context.Parameters.GetString("ExternalCommand").Trim();
        var codes = new List<CodeResult>();
        var errors = new List<string>();

        context.Report(0.2);

        var useZxing = !string.Equals(mode, "仅外部命令", StringComparison.OrdinalIgnoreCase);
        if (useZxing)
        {
            try
            {
                codes.AddRange(DecodeWithZxing(context, bgr, mode));
            }
            catch (Exception ex)
            {
                errors.Add($"条码识别失败：{ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(command)
            && !string.Equals(mode, "仅二维码", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(mode, "仅一维码", StringComparison.OrdinalIgnoreCase))
        {
            var (barcodeText, error) = OcrSupport.RunExternalCommand(
                command.Contains("{image}", StringComparison.OrdinalIgnoreCase) ? command : command + " {image}",
                roi.Image);
            if (!string.IsNullOrWhiteSpace(error))
            {
                errors.Add(error);
            }

            foreach (var line in barcodeText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var value = line.Trim();
                if (value.Length == 0) continue;
                codes.Add(new CodeResult(value, "Barcode",
                    new[]
                    {
                        new Point2f(0, 0), new Point2f(roi.Rect.Width, 0),
                        new Point2f(roi.Rect.Width, roi.Rect.Height), new Point2f(0, roi.Rect.Height)
                    }, 0.9));
            }
        }

        codes = codes
            .GroupBy(c => c.Text, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(c => c.Score).First())
            .OrderByDescending(c => c.Score)
            .ToList();

        var annotated = bgr.Clone();
        if (context.Parameters.GetBool("Draw", true))
        {
            foreach (var code in codes)
            {
                if (code.Points.Length >= 2)
                {
                    var polygon = code.Points.Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
                    if (polygon.Length >= 3)
                    {
                        Cv2.Polylines(annotated, new[] { polygon }, true, new Scalar(80, 220, 120), 2, LineTypes.AntiAlias);
                    }
                    else
                    {
                        Cv2.Line(annotated, polygon[0], polygon[1], new Scalar(80, 220, 120), 2, LineTypes.AntiAlias);
                    }
                }

                var label = code.Text.Length > 48 ? code.Text[..48] + "…" : code.Text;
                var origin = new Point(
                    Math.Clamp((int)code.CenterX, 0, Math.Max(0, annotated.Width - 8)),
                    Math.Clamp((int)code.CenterY - 8, 14, Math.Max(14, annotated.Height - 4)));
                Cv2.PutText(annotated, label, origin, HersheyFonts.HersheyPlain, 0.7,
                    new Scalar(120, 255, 160), 1, LineTypes.AntiAlias);
            }
        }

        var minScore = context.Parameters.GetDouble("MinScore", 0.1);
        var passed = codes.Any(c => c.Score >= minScore) ? 1d : 0d;
        var text = string.Join("\n", codes.Select(c => c.Text));

        var details = JsonSerializer.Serialize(codes.Select(c => new
        {
            text = c.Text,
            kind = c.Kind,
            score = c.Score,
            x = c.Points.Length == 0 ? 0 : c.Points.Select(p => (double)p.X + roi.Rect.X).Average(),
            y = c.Points.Length == 0 ? 0 : c.Points.Select(p => (double)p.Y + roi.Rect.Y).Average(),
            points = c.Points.Select(p => new { x = (double)p.X + roi.Rect.X, y = (double)p.Y + roi.Rect.Y })
        }));

        var payload = Wrap(annotated);
        context.Report(1);

        var metrics = new Dictionary<string, double>
        {
            ["Count"] = codes.Count,
            ["Passed"] = passed
        };
        roi.AddMetrics(metrics);

        var result = NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["Text"] = text,
                ["Count"] = (double)codes.Count,
                ["Codes"] = details,
                ["Passed"] = passed
            },
            payload,
            metrics);

        if (errors.Count > 0)
        {
            result.Details = string.Join("\n", errors.Distinct());
        }

        return Task.FromResult(result);
    }

    /// <summary>用 ZXing.Net 解码：按灰度亮度源直接送入 Bitmap，支持多码与单码兜底。</summary>
    private static List<CodeResult> DecodeWithZxing(NodeExecutionContext context, Mat bgr, string mode)
    {
        var formats = ResolveFormats(context.Parameters.GetString("Formats", "常用"), mode);
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                TryHarder = true,
                TryInverted = true,
                PossibleFormats = formats
            }
        };

        using var gray = EnsureGray(bgr);
        // Mat.ToBytes() 是图像编码（PNG/BMP），ZXing 需要原始灰度像素，只能用 GetArray 取内存拷贝。
        byte[] pixels;
        if (gray.IsContinuous())
        {
            gray.GetArray(out pixels);
        }
        else
        {
            using var contiguous = gray.Clone();
            contiguous.GetArray(out pixels);
        }

        var results = new List<CodeResult>();
        if (context.Parameters.GetBool("Multi", true))
        {
            var multiple = reader.DecodeMultiple(pixels, gray.Width, gray.Height, RGBLuminanceSource.BitmapFormat.Gray8);
            if (multiple is not null)
            {
                results.AddRange(multiple.Where(r => !string.IsNullOrWhiteSpace(r?.Text)).Select(ToCodeResult));
            }
        }

        if (results.Count == 0 && context.Parameters.GetBool("TrySingle", true))
        {
            var single = reader.Decode(pixels, gray.Width, gray.Height, RGBLuminanceSource.BitmapFormat.Gray8);
            if (single is not null && !string.IsNullOrWhiteSpace(single.Text))
            {
                results.Add(ToCodeResult(single));
            }
        }

        return results;
    }

    private static CodeResult ToCodeResult(Result result)
    {
        var points = result.ResultPoints?
            .Where(p => p is not null)
            .Select(p => new Point2f((float)p.X, (float)p.Y))
            .ToArray() ?? Array.Empty<Point2f>();

        return new CodeResult(result.Text?.Trim() ?? string.Empty, DescribeFormat(result.BarcodeFormat), points, ResolveScore(result));
    }

    /// <summary>二维码按几何定位点给分，一维码按解码是否成功给基础分。</summary>
    private static double ResolveScore(Result result)
    {
        var count = result.ResultPoints?.Length ?? 0;
        var baseScore = result.BarcodeFormat switch
        {
            BarcodeFormat.QR_CODE => count >= 3 ? 0.99 : 0.85,
            BarcodeFormat.DATA_MATRIX => 0.97,
            BarcodeFormat.AZTEC => 0.97,
            BarcodeFormat.PDF_417 => 0.95,
            _ => 0.9
        };
        return baseScore;
    }

    private static string DescribeFormat(BarcodeFormat format) => format switch
    {
        BarcodeFormat.QR_CODE => "QR",
        BarcodeFormat.DATA_MATRIX => "DataMatrix",
        BarcodeFormat.AZTEC => "Aztec",
        BarcodeFormat.PDF_417 => "PDF417",
        BarcodeFormat.CODE_128 => "Code128",
        BarcodeFormat.CODE_39 => "Code39",
        BarcodeFormat.CODE_93 => "Code93",
        BarcodeFormat.EAN_13 => "EAN13",
        BarcodeFormat.EAN_8 => "EAN8",
        BarcodeFormat.UPC_A => "UPCA",
        BarcodeFormat.UPC_E => "UPCE",
        BarcodeFormat.ITF => "ITF",
        BarcodeFormat.CODABAR => "Codabar",
        BarcodeFormat.MAXICODE => "MaxiCode",
        _ => format.ToString()
    };

    private static List<BarcodeFormat> ResolveFormats(string formats, string mode)
    {
        if (string.Equals(mode, "仅二维码", StringComparison.OrdinalIgnoreCase))
        {
            return new List<BarcodeFormat>
            {
                BarcodeFormat.QR_CODE, BarcodeFormat.DATA_MATRIX, BarcodeFormat.AZTEC, BarcodeFormat.PDF_417
            };
        }

        var oneDimensional = new List<BarcodeFormat>
        {
            BarcodeFormat.CODE_128, BarcodeFormat.CODE_39, BarcodeFormat.CODE_93,
            BarcodeFormat.EAN_13, BarcodeFormat.EAN_8,
            BarcodeFormat.UPC_A, BarcodeFormat.UPC_E,
            BarcodeFormat.ITF, BarcodeFormat.CODABAR
        };

        if (string.Equals(mode, "仅一维码", StringComparison.OrdinalIgnoreCase))
        {
            return oneDimensional;
        }

        var twoDimensional = new List<BarcodeFormat>
        {
            BarcodeFormat.QR_CODE, BarcodeFormat.DATA_MATRIX, BarcodeFormat.AZTEC
        };

        return formats switch
        {
            "二维码" => new List<BarcodeFormat> { BarcodeFormat.QR_CODE, BarcodeFormat.DATA_MATRIX, BarcodeFormat.AZTEC, BarcodeFormat.PDF_417 },
            "一维码" => oneDimensional,
            "全部" => twoDimensional
                .Append(BarcodeFormat.PDF_417)
                .Append(BarcodeFormat.MAXICODE)
                .Concat(oneDimensional)
                .ToList(),
            _ => twoDimensional.Concat(oneDimensional).ToList()
        };
    }
}
