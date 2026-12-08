using OpenCvSharp.Dnn;
using VisionFlow.Core.Diagnostics;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>
/// YOLO ONNX 模型缓存。实时相机检测时避免每帧重新解析模型；
/// 通过信号量保证同一个 Net 不会被并发 Forward。
/// </summary>
public static class YoloModelCache
{
    // 弱引用缓存：没有实时检测占用时，模型可被 GC 回收，避免多模型/多版本长期驻留。
    private static readonly WeakReferenceCache<string, YoloModelEntry> Entries = new(8);

    public static async Task<YoloModelLease> AcquireAsync(string modelPath, CancellationToken cancellationToken = default)
    {
        var key = BuildKey(modelPath);
        var entry = Entries.GetOrAdd(key, _ => new YoloModelEntry(modelPath));
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            entry.EnsureLoaded();
            return new YoloModelLease(entry);
        }
        catch
        {
            entry.Gate.Release();
            throw;
        }
    }

    /// <summary>模型文件被替换后，用新的时间戳/长度生成新键，旧缓存自然失效。</summary>
    private static string BuildKey(string modelPath)
    {
        try
        {
            var info = new FileInfo(modelPath);
            return $"{Path.GetFullPath(modelPath)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return Path.GetFullPath(modelPath);
        }
    }
}

internal sealed class YoloModelEntry
{
    public YoloModelEntry(string path)
    {
        Path = path;
        Gate = new SemaphoreSlim(1, 1);
    }

    public string Path { get; }

    public SemaphoreSlim Gate { get; }

    public Net? Net { get; private set; }

    public string[] OutputNames { get; private set; } = Array.Empty<string>();

    public void EnsureLoaded()
    {
        if (Net is not null)
        {
            return;
        }

        Net = CvDnn.ReadNetFromOnnx(Path);
        var names = Net.GetUnconnectedOutLayersNames();
        OutputNames = names is null
            ? Array.Empty<string>()
            : names.Select(name => name ?? string.Empty).ToArray();
    }
}

/// <summary>一次模型使用租约，释放时归还并发门。</summary>
public sealed class YoloModelLease : IDisposable
{
    private readonly YoloModelEntry _entry;
    private int _disposed;

    internal YoloModelLease(YoloModelEntry entry)
    {
        _entry = entry;
    }

    public Net Net => _entry.Net!;

    public string[] OutputNames => _entry.OutputNames;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _entry.Gate.Release();
        }
    }
}