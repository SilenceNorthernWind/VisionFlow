using System.Globalization;
using OpenCvSharp;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>ONNX / YOLO 推理共用的预处理与数值处理工具。</summary>
public static class DnnModelSupport
{
    /// <summary>
    /// 等比缩放并居中填充到目标尺寸，返回新图像以及把检测框映射回原图所需的比例和偏移。
    /// </summary>
    public static Mat Letterbox(Mat source, int targetWidth, int targetHeight, Scalar padding, out double scale, out int padX, out int padY)
    {
        var ratio = Math.Min(targetWidth / (double)source.Width, targetHeight / (double)source.Height);
        var newWidth = Math.Max(1, (int)Math.Round(source.Width * ratio));
        var newHeight = Math.Max(1, (int)Math.Round(source.Height * ratio));

        using var resized = new Mat();
        Cv2.Resize(source, resized, new Size(newWidth, newHeight), 0, 0, InterpolationFlags.Linear);

        padX = (targetWidth - newWidth) / 2;
        padY = (targetHeight - newHeight) / 2;
        scale = ratio;

        var result = new Mat();
        Cv2.CopyMakeBorder(
            resized,
            result,
            padY,
            Math.Max(0, targetHeight - newHeight - padY),
            padX,
            Math.Max(0, targetWidth - newWidth - padX),
            BorderTypes.Constant,
            padding);

        return result;
    }

    public static Mat EnsureBgr(Mat source)
    {
        if (source.Channels() == 3) return source.Clone();

        var color = new Mat();
        Cv2.CvtColor(source, color, source.Channels() == 4 ? ColorConversionCodes.BGRA2BGR : ColorConversionCodes.GRAY2BGR);
        return color;
    }

    public static Mat ToFloatMat(Mat source)
    {
        if (source.Type() == MatType.CV_32FC1 || source.Type() == MatType.CV_32FC2 ||
            source.Type() == MatType.CV_32FC3 || source.Type() == MatType.CV_32FC4)
        {
            return source.Clone();
        }

        var converted = new Mat();
        source.ConvertTo(converted, MatType.CV_32F);
        return converted;
    }

    public static Scalar ParseMean(string text)
    {
        var values = ParseNumbers(text);
        return values.Length switch
        {
            0 => Scalar.All(0),
            1 => Scalar.All(values[0]),
            _ => new Scalar(
                values[0],
                values.Length > 1 ? values[1] : values[0],
                values.Length > 2 ? values[2] : values[0],
                values.Length > 3 ? values[3] : 0)
        };
    }

    public static double[] ParseNumbers(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<double>();

        return text
            .Split(new[] { ',', ';', ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : double.NaN)
            .Where(value => !double.IsNaN(value))
            .ToArray();
    }

    /// <summary>把类别名称中的非 ASCII 字符替换掉，避免 OpenCV Hershey 字体显示成“???”。</summary>
    public static string AsciiLabel(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var chars = text.Select(c => c <= 0x7F ? c : '_').ToArray();
        return new string(chars);
    }
}
