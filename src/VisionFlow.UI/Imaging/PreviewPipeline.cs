using System.Windows.Media.Imaging;
using VisionFlow.Core.Diagnostics;

namespace VisionFlow.UI.Imaging;

/// <summary>
/// 后台预览渲染管线：把引擎线程上克隆出来的图像在有限并发下转成 BitmapSource。
/// 与 UI 线程解耦，避免大图转码阻塞节点状态回写；并发上限防止并行流程把 CPU 打满。
/// </summary>
public sealed class PreviewPipeline : IDisposable
{
    private readonly SemaphoreSlim _gate;
    private bool _disposed;

    public PreviewPipeline(int maxConcurrency = 2)
    {
        _gate = new SemaphoreSlim(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
    }

    /// <summary>
    /// 转换预览图。<paramref name="ownsValue"/> 为 true 时，转换结束会释放克隆对象（Mat / OpenCvImagePayload）。
    /// </summary>
    public Task<BitmapSource?> ConvertAsync(
        object? value,
        bool ownsValue,
        int maxDimension = 0,
        CancellationToken cancellationToken = default)
    {
        if (value is null)
        {
            return Task.FromResult<BitmapSource?>(null);
        }

        if (value is BitmapSource bitmap)
        {
            return Task.FromResult<BitmapSource?>(bitmap);
        }

        if (_disposed)
        {
            DisposeOwned(value, ownsValue);
            return Task.FromResult<BitmapSource?>(null);
        }

        return Task.Run(async () =>
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var span = PerfTrace.Begin("预览渲染", "render");
                return MatPreview.ToPreviewBitmapSource(value, maxDimension);
            }
            finally
            {
                DisposeOwned(value, ownsValue);
                _gate.Release();
            }
        }, cancellationToken);
    }

    /// <summary>为跨线程渲染克隆图像；调用方负责把 owns 标记回传给 ConvertAsync。</summary>
    public static object? CloneForRender(object? value, out bool owns)
    {
        switch (value)
        {
            case null:
                owns = false;
                return null;
            case Algorithms.Base.OpenCvImagePayload payload:
                owns = true;
                return new Algorithms.Base.OpenCvImagePayload(payload.Mat.Clone());
            case OpenCvSharp.Mat mat:
                owns = true;
                return mat.Clone();
            default:
                owns = false;
                return value;
        }
    }

    public static void DisposeOwned(object? value, bool owns)
    {
        if (!owns) return;

        try
        {
            switch (value)
            {
                case Algorithms.Base.OpenCvImagePayload payload:
                    payload.Dispose();
                    break;
                case OpenCvSharp.Mat mat:
                    mat.Dispose();
                    break;
            }
        }
        catch
        {
            // 关闭流程时忽略释放异常。
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gate.Dispose();
    }
}
