using OpenCvSharp;
using VisionFlow.Algorithms.Base;

namespace VisionFlow.Sdk;

internal static class ImageEncoding
{
    public static bool TrySave(object? payload, string filePath)
    {
        var mat = ToMat(payload);
        if (mat is null || string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            return Cv2.ImWrite(filePath, mat);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static byte[] TryEncode(object? payload, string extension)
    {
        var mat = ToMat(payload);
        if (mat is null)
        {
            return Array.Empty<byte>();
        }

        try
        {
            Cv2.ImEncode(string.IsNullOrWhiteSpace(extension) ? ".png" : extension, mat, out var buffer);
            return buffer;
        }
        catch (Exception ex) when (ex is OpenCVException or ArgumentException)
        {
            return Array.Empty<byte>();
        }
    }

    private static Mat? ToMat(object? payload)
        => payload switch
        {
            OpenCvImagePayload wrapper => wrapper.Mat,
            Mat mat => mat,
            _ => null
        };
}
