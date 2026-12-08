using System.Globalization;
using OpenCvSharp;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>分类 / 分割 / 旋转框等 ONNX 节点共用的预处理、输出展平与标签读取。</summary>
public static class OnnxInferenceSupport
{
    /// <summary>把 BGR 图像转换为模型输入张量；letterbox 时返回还原所需的缩放比与填充偏移。</summary>
    public static OnnxTensor CreateInput(Mat source, int width, int height, double scale, Scalar mean, bool swapRb,
        bool letterbox, out double ratio, out int padX, out int padY)
        => OnnxInputBuilder.FromBgr(source, width, height, scale, mean, swapRb, letterbox,
            out ratio, out padX, out padY);

    public static float[] Flatten(OnnxTensor output) => output.Data;

    public static float[] Softmax(float[] values, int offset, int count)
    {
        if (count <= 0 || offset + count > values.Length)
        {
            offset = 0;
            count = values.Length;
        }

        var result = new float[count];
        var max = float.MinValue;
        for (var i = 0; i < count; i++)
        {
            max = Math.Max(max, values[offset + i]);
        }

        var sum = 0d;
        for (var i = 0; i < count; i++)
        {
            var exp = Math.Exp(values[offset + i] - max);
            result[i] = (float)exp;
            sum += exp;
        }

        if (sum > 0)
        {
            for (var i = 0; i < count; i++)
            {
                result[i] = (float)(result[i] / sum);
            }
        }

        return result;
    }

    public static string[] LoadLabels(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return Array.Empty<string>();
        }

        return File.ReadAllLines(path)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();
    }

    public static string LabelOf(string[] labels, int index)
        => index >= 0 && index < labels.Length ? labels[index] : $"class-{index}";

    public static Scalar PaletteColor(int index)
    {
        var palette = new[]
        {
            new Scalar(60, 76, 231), new Scalar(219, 152, 52), new Scalar(52, 168, 83),
            new Scalar(75, 46, 139), new Scalar(213, 124, 20), new Scalar(126, 87, 194),
            new Scalar(0, 193, 255), new Scalar(83, 26, 255)
        };
        return palette[Math.Abs(index) % palette.Length];
    }

    public static string FormatScore(double score) => score.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>把 (1, C, H, W) 或 (C, H, W) 的分割输出解析为类别索引图。</summary>
    public static Mat? ArgMaxMask(OnnxTensor output, out int classCount)
    {
        classCount = 0;
        int channels;
        int height;
        int width;

        if (output.Rank == 4 && output.Size(0) == 1)
        {
            channels = output.Size(1);
            height = output.Size(2);
            width = output.Size(3);
        }
        else if (output.Rank == 3)
        {
            channels = output.Size(0);
            height = output.Size(1);
            width = output.Size(2);
        }
        else if (output.Rank == 2)
        {
            channels = 1;
            height = output.Size(0);
            width = output.Size(1);
        }
        else
        {
            return null;
        }

        if (channels <= 0 || height <= 0 || width <= 0 || channels * height * width > output.Total)
        {
            return null;
        }

        classCount = channels;
        var data = output.Data;

        if (channels == 1)
        {
            var binary = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
            var plane = height * width;
            for (var i = 0; i < plane; i++)
            {
                if (data[i] > 0.5f)
                {
                    binary.Set(i / width, i % width, (byte)1);
                }
            }

            return binary;
        }

        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        var size = height * width;
        for (var i = 0; i < size; i++)
        {
            var best = data[i];
            var bestIndex = 0;
            for (var k = 1; k < channels; k++)
            {
                var value = data[k * size + i];
                if (value > best)
                {
                    best = value;
                    bestIndex = k;
                }
            }

            mask.Set(i / width, i % width, (byte)bestIndex);
        }

        return mask;
    }
}