using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;

namespace VisionFlow.UI.Imaging;

/// <summary>预览渲染策略。界面预览统一走降采样，避免 4K 图每帧产生几十兆像素拷贝。</summary>
public static class PreviewOptions
{
    /// <summary>预览图最长边上限（像素）。0 表示不缩放。</summary>
    public static int MaxDimension { get; set; } = 1280;

    /// <summary>相机实时预览最长边上限。</summary>
    public static int CameraMaxDimension { get; set; } = 1280;

    /// <summary>关闭降采样后所有预览均按原始尺寸渲染。</summary>
    public static bool DownscaleEnabled { get; set; } = true;
}

/// <summary>把 OpenCV Mat / OpenCvImagePayload 转成可跨线程使用的 BitmapSource。</summary>
public static class MatPreview
{
    /// <summary>
    /// 原始分辨率转换（ROI 编辑、模板编辑等需要像素坐标一致的场景）。
    /// </summary>
    public static BitmapSource? ToBitmapSource(object? value)
        => Convert(value, 0);

    /// <summary>
    /// 界面预览转换：默认把最长边限制在 <see cref="PreviewOptions.MaxDimension"/> 内，
    /// 直接拷贝 8 位像素到 BitmapSource，跳过 PNG 编解码，显著降低运行期 CPU 与内存占用。
    /// </summary>
    public static BitmapSource? ToPreviewBitmapSource(object? value, int maxDimension = 0)
    {
        var limit = maxDimension > 0
            ? maxDimension
            : PreviewOptions.DownscaleEnabled ? PreviewOptions.MaxDimension : 0;
        return Convert(value, Math.Max(0, limit));
    }

    private static BitmapSource? Convert(object? value, int maxDimension)
    {
        if (value is null) return null;
        if (value is BitmapSource bitmapSource) return bitmapSource;

        Mat? mat = value switch
        {
            OpenCvImagePayload payload => payload.Mat,
            Mat direct => direct,
            _ => null
        };

        if (mat is null || mat.Empty()) return null;

        Mat? resized = null;
        try
        {
            var source = mat;
            if (maxDimension > 0)
            {
                var longest = Math.Max(mat.Width, mat.Height);
                if (longest > maxDimension)
                {
                    var scale = (double)maxDimension / longest;
                    var width = Math.Max(1, (int)Math.Round(mat.Width * scale));
                    var height = Math.Max(1, (int)Math.Round(mat.Height * scale));
                    resized = new Mat();
                    Cv2.Resize(mat, resized, new OpenCvSharp.Size(width, height), 0, 0, InterpolationFlags.Area);
                    source = resized;
                }
            }

            return FromMat(source);
        }
        catch
        {
            return null;
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private static BitmapSource? FromMat(Mat mat)
    {
        var depth = mat.Depth();
        var channels = mat.Channels();

        if (depth == MatType.CV_8U && channels is 1 or 3 or 4 && mat.IsContinuous())
        {
            var format = channels switch
            {
                1 => PixelFormats.Gray8,
                3 => PixelFormats.Bgr24,
                _ => PixelFormats.Bgra32
            };

            var stride = mat.Cols * channels;
            var length = stride * mat.Rows;
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                Marshal.Copy(mat.Data, buffer, 0, length);
                var bitmap = BitmapSource.Create(mat.Cols, mat.Rows, 96, 96, format, null, buffer, stride);
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        if (channels is < 1 or > 4)
        {
            return EncodeFallback(mat);
        }

        // 非连续内存（ROI 子矩阵）先克隆成连续矩阵；注意不能释放调用方的 Mat。
        Mat contiguous = mat.IsContinuous() ? mat : mat.Clone();
        try
        {
            if (depth == MatType.CV_8U)
            {
                // 克隆后必然连续，递归会进入上面的快速分支。
                return FromMat(contiguous);
            }

            using var converted = new Mat();
            double scale = depth switch
            {
                MatType.CV_16U => 1.0 / 257,
                MatType.CV_16S => 1.0 / 257,
                MatType.CV_32F => 255,
                _ => 1
            };
            contiguous.ConvertTo(converted, MatType.CV_8UC(channels), scale);
            return FromMat(converted);
        }
        catch
        {
            return EncodeFallback(mat);
        }
        finally
        {
            if (!ReferenceEquals(contiguous, mat))
            {
                contiguous.Dispose();
            }
        }

        static BitmapSource? EncodeFallback(Mat source)
        {
            try
            {
                Cv2.ImEncode(".png", source, out var bytes);
                if (bytes.Length == 0) return null;
                using var stream = new MemoryStream(bytes);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch
            {
                return null;
            }
        }
    }
}
