using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using OpenCvSharp;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>
/// 16 位深度图/TIF 读取、伪彩映射与剖面取值。
/// 算法对应 via-visual3dtool 的 <c>ImageData3DUExtensions</c>：直方图主峰分割、
/// HSV 伪彩、浓淡渲染与 65535 级直方图统计。
/// </summary>
public static class DepthImage
{
    /// <summary>
    /// 读取单通道 16 位 TIF/PNG 深度图。文件不是 16 位单通道时返回失败原因。
    /// </summary>
    public static bool TryLoad(string filePath, out DepthSnapshot? snapshot, out string? error)
    {
        snapshot = null;
        error = null;

        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "未配置文件路径。";
            return false;
        }

        if (!File.Exists(filePath))
        {
            error = $"文件不存在：{filePath}";
            return false;
        }

        Mat mat;
        try
        {
            mat = Cv2.ImRead(filePath, ImreadModes.Unchanged);
        }
        catch (Exception ex) when (ex is OpenCVException or ArgumentException)
        {
            error = $"读取深度图失败：{ex.Message}";
            return false;
        }

        using (mat)
        {
            if (mat.Empty())
            {
                error = $"读取深度图失败：{filePath} 内容为空或格式不受支持。";
                return false;
            }

            if (mat.Depth() != MatType.CV_16U)
            {
                error = $"深度图必须是 16 位单通道：当前为 {mat.Depth()}，{mat.Channels()} 通道。";
                return false;
            }

            if (mat.Channels() != 1)
            {
                error = $"深度图必须是单通道：当前为 {mat.Channels()} 通道。";
                return false;
            }

            var width = mat.Width;
            var height = mat.Height;
            var data = new ushort[width * height];

            var stride = (int)mat.Step();
            var rowBytes = new byte[width * sizeof(ushort)];
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(mat.Data, y * stride), rowBytes, 0, rowBytes.Length);
                MemoryMarshal.Cast<byte, ushort>(rowBytes.AsSpan())
                    .CopyTo(data.AsSpan(y * width, width));
            }

            snapshot = new DepthSnapshot(data, width, height, 1, 1, 1);
            return true;
        }
    }

    /// <summary>深度数据的取值范围与有效像素统计。</summary>
    public static (int Min, int Max, double Mean, int Valid, int Zero) GetStatistics(DepthSnapshot depth)
    {
        ArgumentNullException.ThrowIfNull(depth);

        var min = int.MaxValue;
        var max = int.MinValue;
        long sum = 0;
        var valid = 0;
        var zero = 0;

        foreach (var value in depth.Data)
        {
            if (value == 0)
            {
                zero++;
                continue;
            }

            valid++;
            sum += value;
            if (value < min) min = value;
            if (value > max) max = value;
        }

        if (valid == 0)
        {
            return (0, 0, 0, 0, zero);
        }

        return (min, max, (double)sum / valid, valid, zero);
    }

    /// <summary>
    /// 用直方图主峰确定目标所在的高度窗口，窗口之外的像素置 0。
    /// 对应参考实现的 512 bin 直方图 ±128 bin 处理。
    /// </summary>
    public static DepthSnapshot SegmentMainRegion(DepthSnapshot depth, int bins = 512, int window = 128)
    {
        ArgumentNullException.ThrowIfNull(depth);

        var histogram = CalcHistogram(depth, bins);
        var maxValue = depth.Data.Length == 0 ? 0 : depth.Data.Max();
        if (maxValue == 0)
        {
            return DepthSnapshot.From(depth);
        }

        var binWidth = (double)maxValue / bins;
        var peak = 0;
        for (var i = 1; i < histogram.Length; i++)
        {
            if (histogram[i] > histogram[peak]) peak = i;
        }

        // 直方图按 0..65535 全量域分 bin，回算灰度区间必须用同一尺度，
        // 否则区间会整体偏低，正常高度被当成背景清零。
        var range = (double)ushort.MaxValue / bins;
        var low = Math.Max(0, peak - window) * range;
        var high = Math.Min(bins, peak + window) * range;

        var data = new ushort[depth.Data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            var value = depth.Data[i];
            data[i] = value < low || value > high ? (ushort)0 : value;
        }

        return new DepthSnapshot(data, depth.Width, depth.Height,
            depth.XResolution, depth.YResolution, depth.ZResolution, depth.Datum);
    }

    /// <summary>
    /// 映射为 8 位灰度图：按 lowGray/HighGray 拉伸。
    /// </summary>
    public static byte[] ToGrayBytes(DepthSnapshot depth, ushort lowGray = 0, ushort highGray = ushort.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(depth);

        var bytes = new byte[depth.Data.Length];
        var span = highGray <= lowGray ? 1.0 : highGray - lowGray;

        Parallel.For(0, depth.Data.Length, i =>
        {
            var value = depth.Data[i];
            if (value < lowGray) value = lowGray;
            if (value > highGray) value = highGray;

            var gray = (int)((value - lowGray) / span * 255.0);
            bytes[i] = (byte)Math.Clamp(gray, 0, 255);
        });

        return bytes;
    }

    /// <summary>
    /// 伪彩映射（BGR 三通道字节）。色相从 <paramref name="lowColor"/>(默认 240 蓝) 
    /// 渐变到 <paramref name="highColor"/>(默认 0 红)，与参考实现一致。
    /// </summary>
    public static byte[] ToPseudoColorBytes(
        DepthSnapshot depth,
        ushort lowGray = 0,
        ushort highGray = ushort.MaxValue,
        byte lowColor = 240,
        byte highColor = 0)
    {
        ArgumentNullException.ThrowIfNull(depth);

        var palette = BuildPseudoPalette(lowColor, highColor);
        var bytes = new byte[depth.Data.Length * 3];
        var span = highGray <= lowGray ? 1.0 : highGray - lowGray;

        Parallel.For(0, depth.Data.Length, i =>
        {
            var value = depth.Data[i];
            if (value < lowGray) value = lowGray;
            if (value > highGray) value = highGray;

            var level = (int)((value - lowGray) / span * 255.0);
            level = Math.Clamp(level, 0, 255);

            if (value == 0)
            {
                bytes[i * 3] = 0;
                bytes[i * 3 + 1] = 0;
                bytes[i * 3 + 2] = 0;
                return;
            }

            var color = palette[level];
            bytes[i * 3] = color.B;
            bytes[i * 3 + 1] = color.G;
            bytes[i * 3 + 2] = color.R;
        });

        return bytes;
    }

    /// <summary>浓淡处理图：按高度做 Lambert 光照，产生立体明暗，适合看细节。</summary>
    public static byte[] ToShadedBytes(DepthSnapshot depth, ushort lowGray = 0, ushort highGray = ushort.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(depth);

        var width = depth.Width;
        var height = depth.Height;
        var bytes = new byte[depth.Data.Length];
        var span = highGray <= lowGray ? 1.0 : highGray - lowGray;

        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var left = (int)depth.GetPixel(x - 1, y);
                var right = (int)depth.GetPixel(x + 1, y);
                var up = (int)depth.GetPixel(x, y - 1);
                var down = (int)depth.GetPixel(x, y + 1);

                // 梯度方向作为法向，固定光照方向得到明暗。
                var dx = left - right;
                var dy = up - down;
                var magnitude = Math.Sqrt((double)dx * dx + (double)dy * dy + 4096.0);
                var shade = (dx * 0.5 + dy * 0.5 + 64.0) / magnitude;
                shade = Math.Clamp(shade, 0.0, 1.0) * 255.0;

                var value = depth.Data[y * width + x];
                var baseGray = value == 0 ? 0 : (value - lowGray) / span * 255.0;
                bytes[y * width + x] = (byte)Math.Clamp(baseGray * 0.35 + shade * 0.65, 0, 255);
            }
        });

        return bytes;
    }

    /// <summary>65535 级直方图，索引即灰度值。对应参考实现的 <c>CalcHist</c>。</summary>
    public static int[] CalcHistogram(DepthSnapshot depth, int bins = 65535)
    {
        ArgumentNullException.ThrowIfNull(depth);
        if (bins <= 0) bins = 65535;

        var histogram = new int[bins];
        var scale = (double)bins / ushort.MaxValue;

        foreach (var value in depth.Data)
        {
            var index = (int)(value * scale);
            if (index >= bins) index = bins - 1;
            histogram[index]++;
        }

        return histogram;
    }

    /// <summary>取整行高度值（用于剖面曲线），返回扣除基准后的相对高度。</summary>
    public static double[] GetRowProfile(DepthSnapshot depth, int row, int datum, int step = 1)
    {
        ArgumentNullException.ThrowIfNull(depth);

        row = Math.Clamp(row, 0, depth.Height - 1);
        step = Math.Max(1, step);
        var length = (depth.Width + step - 1) / step;
        var profile = new double[length];

        for (var i = 0; i < length; i++)
        {
            var x = Math.Min(i * step, depth.Width - 1);
            profile[i] = depth.Data[row * depth.Width + x] - datum;
        }

        return profile;
    }

    private static (byte B, byte G, byte R)[] BuildPseudoPalette(byte lowColor, byte highColor)
    {
        var palette = new (byte B, byte G, byte R)[256];
        for (var i = 0; i < 256; i++)
        {
            var hue = lowColor + (double)(highColor - lowColor) / 255.0 * i;
            var (r, g, b) = ColorFromHsv(hue, 1.0, 1.0);
            palette[i] = (b, g, r);
        }

        palette[0] = (0, 0, 0);
        return palette;
    }

    private static (byte R, byte G, byte B) ColorFromHsv(double hue, double saturation, double value)
    {
        var sector = Convert.ToInt32(Math.Floor(hue / 60.0)) % 6;
        var fraction = hue / 60.0 - Math.Floor(hue / 60.0);
        value *= 255.0;

        var v = Convert.ToInt32(value);
        var p = Convert.ToInt32(value * (1.0 - saturation));
        var q = Convert.ToInt32(value * (1.0 - fraction * saturation));
        var t = Convert.ToInt32(value * (1.0 - (1.0 - fraction) * saturation));

        return sector switch
        {
            0 => (Byte(v), Byte(t), Byte(p)),
            1 => (Byte(q), Byte(v), Byte(p)),
            2 => (Byte(p), Byte(v), Byte(t)),
            3 => (Byte(p), Byte(q), Byte(v)),
            4 => (Byte(t), Byte(p), Byte(v)),
            _ => (Byte(v), Byte(p), Byte(q))
        };

        static byte Byte(int raw) => (byte)Math.Clamp(raw, 0, 255);
    }
}
