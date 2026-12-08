using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>一次 ONNX 输出的张量快照：名称、维度与连续浮点数据。</summary>
public sealed class OnnxTensor
{
    public OnnxTensor(string name, int[] dimensions, float[] data)
    {
        Name = name;
        Dimensions = dimensions;
        Data = data;
    }

    public string Name { get; }

    public int[] Dimensions { get; }

    public float[] Data { get; }

    public int Rank => Dimensions.Length;

    public int Total => Data.Length;

    public DenseTensor<float> ToTensor() => new(Data, Dimensions);

    /// <summary>取第 index 维长度，越界返回 1。</summary>
    public int Size(int index)
        => index >= 0 && index < Dimensions.Length ? Dimensions[index] : 1;
}

/// <summary>把 OpenCV 图像转换成 ONNX 输入张量（NCHW）。</summary>
public static class OnnxInputBuilder
{
    /// <summary>TORCHVISION 的 ImageNet 均值，按 R、G、B 顺序。</summary>
    public static readonly float[] ImageNetMean = { 0.485f, 0.456f, 0.406f };

    /// <summary>TORCHVISION 的 ImageNet 标准差，按 R、G、B 顺序。</summary>
    public static readonly float[] ImageNetStd = { 0.229f, 0.224f, 0.225f };

    /// <summary>
    /// 生成 1×3×H×W 输入张量。mean/std 按输出通道顺序给出；
    /// swapRb 决定第一个通道取 R 还是 B。letterbox 时等比缩放加 114 灰边填充。
    /// </summary>
    public static OnnxTensor FromImage(
        Mat source,
        int width,
        int height,
        float[] mean,
        float[] std,
        bool swapRb,
        bool letterbox,
        out double ratio,
        out int padX,
        out int padY)
        => Build(source, width, height, mean, std, swapRb, letterbox, 1d, out ratio, out padX, out padY);

    /// <summary>YOLO 常用预处理：BGR→RGB，除以 255，不做均值方差归一化。</summary>
    public static OnnxTensor FromBgr255(Mat source, int width, int height, bool swapRb, bool letterbox,
        out double ratio, out int padX, out int padY)
        => Build(source, width, height, Zero, One, swapRb, letterbox, 1d / 255d,
            out ratio, out padX, out padY);

    /// <summary>DETR 系列预处理：BGR→RGB，除以 255 后按 ImageNet 均值方差归一化。</summary>
    public static OnnxTensor FromImageNet(Mat source, int width, int height, out double ratio, out int padX, out int padY)
        => Build(source, width, height, ImageNetMean, ImageNetStd, swapRb: true, letterbox: true, 1d / 255d,
            out ratio, out padX, out padY);

    /// <summary>通用预处理：按 scale 缩放后减去均值，mean 依次对应输出通道。</summary>
    public static OnnxTensor FromBgr(Mat source, int width, int height, double scale, Scalar mean, bool swapRb,
        bool letterbox, out double ratio, out int padX, out int padY)
        => Build(source, width, height,
            new[] { (float)mean.Val0, (float)mean.Val1, (float)mean.Val2 }, One, swapRb, letterbox, scale,
            out ratio, out padX, out padY);

    /// <summary>PaddleOCR 风格归一化：(像素 × scale − mean) ÷ std，mean/std 按 R、G、B 给出。</summary>
    public static OnnxTensor FromBgrNormalized(Mat source, int width, int height, double scale,
        float[] mean, float[] std, bool swapRb, bool letterbox,
        out double ratio, out int padX, out int padY)
        => Build(source, width, height, mean, std, swapRb, letterbox, scale,
            out ratio, out padX, out padY);

    private static readonly float[] Zero = { 0, 0, 0 };
    private static readonly float[] One = { 1, 1, 1 };

    private static OnnxTensor Build(
        Mat source,
        int width,
        int height,
        float[] mean,
        float[] std,
        bool swapRb,
        bool letterbox,
        double scale,
        out double ratio,
        out int padX,
        out int padY)
    {
        using var prepared = PrepareImage(source, width, height, letterbox, out ratio, out padX, out padY);

        var data = new float[3 * width * height];
        FillPlanes(prepared, width, height, (float)scale, mean, std, swapRb, data);
        return new OnnxTensor("input", new[] { 1, 3, height, width }, data);
    }

    /// <summary>把图像缩放到模型输入尺寸，letterbox 时用 114 灰边填充。</summary>
    private static Mat PrepareImage(Mat source, int width, int height, bool letterbox,
        out double ratio, out int padX, out int padY)
    {
        ratio = 1;
        padX = 0;
        padY = 0;

        if (letterbox)
        {
            return DnnModelSupport.Letterbox(source, width, height, Scalar.All(114), out ratio, out padX, out padY);
        }

        ratio = Math.Min(width / (double)Math.Max(1, source.Width), height / (double)Math.Max(1, source.Height));
        var resized = new Mat();
        Cv2.Resize(source, resized, new Size(width, height), 0, 0, InterpolationFlags.Linear);
        return resized;
    }

    private static void FillPlanes(Mat bgr, int width, int height, float scale,
        float[] mean, float[] std, bool swapRb, float[] data)
    {
        var planeSize = width * height;
        var rowBytes = width * 3;
        var buffer = new byte[rowBytes];

        for (var y = 0; y < height; y++)
        {
            Marshal.Copy(bgr.Ptr(y), buffer, 0, rowBytes);
            var rowOffset = y * width;

            for (var x = 0; x < width; x++)
            {
                var i = x * 3;
                var blue = buffer[i] * scale;
                var green = buffer[i + 1] * scale;
                var red = buffer[i + 2] * scale;

                var first = swapRb ? red : blue;
                var third = swapRb ? blue : red;

                data[rowOffset + x] = (first - mean[0]) / std[0];
                data[planeSize + rowOffset + x] = (green - mean[1]) / std[1];
                data[2 * planeSize + rowOffset + x] = (third - mean[2]) / std[2];
            }
        }
    }
}
