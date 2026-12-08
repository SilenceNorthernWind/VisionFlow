using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;

namespace VisionFlow.UI.Imaging;

/// <summary>把原始 Mat 或预览 BitmapSource 另存为图片文件。</summary>
public static class ImageExport
{
    public static bool Save(object? raw, BitmapSource? bitmap, string baseName, string title = "保存图像")
    {
        var mat = raw switch
        {
            OpenCvImagePayload payload => payload.Mat,
            Mat direct => direct,
            _ => null
        };

        if (mat is null && bitmap is null)
        {
            MessageBox.Show("当前没有可保存的图像。", "VisionFlow", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = "PNG 图像 (*.png)|*.png|JPEG 图像 (*.jpg)|*.jpg|BMP 图像 (*.bmp)|*.bmp|TIFF 图像 (*.tif)|*.tif",
            DefaultExt = ".png",
            AddExtension = true,
            FileName = Sanitize(baseName) + ".png"
        };

        if (dialog.ShowDialog() != true)
        {
            return false;
        }

        try
        {
            if (mat is not null && !mat.Empty())
            {
                return SaveMat(mat, dialog.FileName);
            }

            return SaveBitmap(bitmap!, dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存图像失败：{ex.Message}", "VisionFlow", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private static bool SaveMat(Mat mat, string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var encodeExtension = extension switch
        {
            ".jpg" or ".jpeg" => ".jpg",
            ".bmp" => ".bmp",
            ".tif" or ".tiff" => ".tif",
            _ => ".png"
        };

        if (!Cv2.ImEncode(encodeExtension, mat, out var bytes) || bytes.Length == 0)
        {
            return false;
        }

        File.WriteAllBytes(path, bytes);
        return true;
    }

    private static bool SaveBitmap(BitmapSource bitmap, string path)
    {
        BitmapEncoder encoder = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
            ".bmp" => new BmpBitmapEncoder(),
            ".tif" or ".tiff" => new TiffBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };

        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var stream = File.Create(path);
        encoder.Save(stream);
        return true;
    }

    private static string Sanitize(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "image";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "image" : safe;
    }
}
