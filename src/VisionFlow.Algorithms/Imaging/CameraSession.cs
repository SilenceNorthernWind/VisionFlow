using OpenCvSharp;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>
/// 相机采集会话。基于 OpenCvSharp VideoCapture（Windows 下优先 DirectShow），
/// 供相机节点单帧取图和实时预览窗口共用。
/// </summary>
public sealed class CameraSession : IDisposable
{
    private VideoCapture? _capture;

    public int Width { get; private set; }

    public int Height { get; private set; }

    public int Index { get; }

    private CameraSession(int index)
    {
        Index = index;
    }

    public static CameraSession? Open(
        int index,
        int width = 0,
        int height = 0,
        double fps = 0,
        string backend = "自动",
        int warmupFrames = 3)
    {
        foreach (var api in ResolveApis(backend))
        {
            var session = TryOpen(index, width, height, fps, warmupFrames, api);
            if (session is not null)
            {
                return session;
            }
        }

        return null;
    }

    /// <summary>尝试 0..maxIndex 的相机序号，返回能够打开的设备。</summary>
    public static IReadOnlyList<int> Probe(int maxIndex = 6)
    {
        var result = new List<int>();
        for (var index = 0; index <= maxIndex; index++)
        {
            using var capture = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
            if (capture.IsOpened())
            {
                result.Add(index);
            }
        }

        return result;
    }

    public bool Read(Mat frame)
    {
        if (_capture is null || !_capture.IsOpened())
        {
            return false;
        }

        return _capture.Read(frame) && !frame.Empty();
    }

    public void Dispose()
    {
        _capture?.Release();
        _capture?.Dispose();
        _capture = null;
    }

    private static CameraSession? TryOpen(
        int index,
        int width,
        int height,
        double fps,
        int warmupFrames,
        VideoCaptureAPIs api)
    {
        VideoCapture? capture = null;
        try
        {
            capture = new VideoCapture(index, api);
            if (!capture.IsOpened())
            {
                capture.Dispose();
                return null;
            }

            if (width > 0) capture.Set(VideoCaptureProperties.FrameWidth, width);
            if (height > 0) capture.Set(VideoCaptureProperties.FrameHeight, height);
            if (fps > 0) capture.Set(VideoCaptureProperties.Fps, fps);

            using var warmup = new Mat();
            for (var i = 0; i < Math.Clamp(warmupFrames, 0, 60); i++)
            {
                capture.Read(warmup);
            }

            var session = new CameraSession(index) { _capture = capture };
            session.Width = (int)Math.Round(capture.Get(VideoCaptureProperties.FrameWidth));
            session.Height = (int)Math.Round(capture.Get(VideoCaptureProperties.FrameHeight));
            return session;
        }
        catch
        {
            capture?.Dispose();
            return null;
        }
    }

    private static IEnumerable<VideoCaptureAPIs> ResolveApis(string backend)
    {
        if (string.Equals(backend, "DirectShow", StringComparison.OrdinalIgnoreCase)
            || string.Equals(backend, "DSHOW", StringComparison.OrdinalIgnoreCase))
        {
            yield return VideoCaptureAPIs.DSHOW;
            yield break;
        }

        if (string.Equals(backend, "MSMF", StringComparison.OrdinalIgnoreCase))
        {
            yield return VideoCaptureAPIs.MSMF;
            yield break;
        }

        yield return VideoCaptureAPIs.DSHOW;
        yield return VideoCaptureAPIs.MSMF;
        yield return VideoCaptureAPIs.ANY;
    }
}