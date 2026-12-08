using OpenCvSharp;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Base;

/// <summary>OpenCV 图像载荷，实现 Core 的 IImagePayload，供检查点与 UI 预览识别。</summary>
public sealed class OpenCvImagePayload : IImagePayload, IDisposable
{
    public OpenCvImagePayload(Mat mat)
    {
        Mat = mat;
    }

    public Mat Mat { get; }

    public int Width => Mat.Width;

    public int Height => Mat.Height;

    public int Channels => Mat.Channels();

    public void Dispose() => Mat.Dispose();
}

/// <summary>算法节点基类，集中处理输入图像、进度、结果包装等重复逻辑。</summary>
public abstract class AlgorithmNodeBase : Core.Abstractions.IAlgorithmNode
{
    public abstract NodeTypeDescriptor Descriptor { get; }

    public abstract Task<NodeResult> ExecuteAsync(NodeExecutionContext context);

    protected static Mat? GetImage(NodeExecutionContext context, string port = "Image")
    {
        var value = context.GetInput(port);
        return value switch
        {
            OpenCvImagePayload payload => payload.Mat,
            Mat mat => mat,
            _ => null
        };
    }

    protected static Mat RequireImage(NodeExecutionContext context, string port = "Image")
        => GetImage(context, port) ?? throw new InvalidOperationException($"输入端口“{port}”没有有效图像，请检查上下游连线。");

    protected static OpenCvImagePayload Wrap(Mat mat) => new(mat);

    /// <summary>按节点参数与当前运行的位置修正裁剪 ROI；未启用时直接返回原图。</summary>
    protected static RoiScope ApplyRoi(NodeExecutionContext context, Mat source)
        => RoiSupport.Apply(context.Parameters, source, CurrentPose(context));

    /// <summary>读取当前运行的位置修正（未设置时返回 null）。</summary>
    protected static PoseOffset? CurrentPose(NodeExecutionContext context)
        => context.SharedState.TryGetValue(VisionFlow.Core.Models.RunSharedKeys.PoseCorrection, out var value)
            ? value as PoseOffset
            : null;

    protected static NodeResult Fail(string message) => NodeResult.Failure(message);

    protected static Mat EnsureGray(Mat source)
    {
        if (source.Channels() == 1)
        {
            return source.Clone();
        }

        var gray = new Mat();
        Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    protected static Mat EnsureBgr(Mat source)
    {
        if (source.Channels() == 3)
        {
            return source.Clone();
        }

        var color = new Mat();
        var code = source.Channels() == 4 ? ColorConversionCodes.BGRA2BGR : ColorConversionCodes.GRAY2BGR;
        Cv2.CvtColor(source, color, code);
        return color;
    }

    protected static Scalar ParseBgr(string text, Scalar fallback)
    {
        var parts = text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3
            || !double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b)
            || !double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var g)
            || !double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r))
        {
            return fallback;
        }

        return new Scalar(b, g, r);
    }

    protected static string ToHex(Scalar bgr)
    {
        var b = (int)Math.Clamp(bgr.Val0, 0, 255);
        var g = (int)Math.Clamp(bgr.Val1, 0, 255);
        var r = (int)Math.Clamp(bgr.Val2, 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    /// <summary>按顺序寻找一个可展示的图像输出。</summary>
    protected static object? FirstImage(params object?[] values)
        => values.OfType<IImagePayload>().FirstOrDefault();
}
