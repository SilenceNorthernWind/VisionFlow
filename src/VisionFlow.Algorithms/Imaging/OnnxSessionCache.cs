using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using VisionFlow.Core.Diagnostics;

namespace VisionFlow.Algorithms.Imaging;

/// <summary>
/// ONNX 模型会话缓存。推理后端使用 Microsoft.ML.OnnxRuntime：
/// OpenCV DNN 的 ONNX 导入器在 GridSample / LayerNormalization / 动态 Shape 等算子上
/// 会直接原生崩溃（无托管异常可捕获），因此统一换成 ORT。
/// <see cref="InferenceSession"/> 的 Run 是线程安全的，缓存本身无需加锁。
/// </summary>
public static class OnnxSessionCache
{
    // 弱引用缓存：没有节点占用时模型可被 GC 回收，避免多模型长期驻留内存。
    private static readonly WeakReferenceCache<string, OnnxModelHandle> Entries = new(16);

    public static OnnxModelHandle Acquire(string modelPath)
        => Entries.GetOrAdd(BuildKey(modelPath), _ => new OnnxModelHandle(modelPath));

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

    public static int Prune() => Entries.Prune();
}

/// <summary>已加载的 ONNX 模型：会话、输入约定输出元数据与尺寸推断。</summary>
public sealed class OnnxModelHandle
{
    internal OnnxModelHandle(string path)
    {
        Path = path;
        Session = new InferenceSession(path);
        InputName = Session.InputMetadata.Keys.First();
        OutputNames = Session.OutputMetadata.Keys.ToArray();

        var dims = Session.InputMetadata[InputName].Dimensions;
        if (dims.Length == 4)
        {
            // 维度为 -1 / 0 表示动态，交给调用方按参数指定。
            InputWidth = dims[3] > 0 ? dims[3] : 0;
            InputHeight = dims[2] > 0 ? dims[2] : 0;
        }

        CustomMetadata = ReadCustomMetadata();
        ClassNames = ParseClassNames(CustomMetadata);
        End2End = ParseBoolean(CustomMetadata, "end2end");
        Task = ParseText(CustomMetadata, "task");
        PreferredInputSize = ParseInputSize(CustomMetadata);
    }

    public string Path { get; }

    public InferenceSession Session { get; }

    public string InputName { get; }

    public string[] OutputNames { get; }

    /// <summary>模型自带的 ONNX 元数据（Ultralytics 会写入 task/names/imgsz/end2end 等）。</summary>
    public IReadOnlyDictionary<string, string> CustomMetadata { get; }

    /// <summary>从 names 元数据解析出的类别名；没有时为空，调用方可回退到外部标签文件。</summary>
    public IReadOnlyList<string> ClassNames { get; }

    /// <summary>模型是否内置 NMS（输出 [1,300,6] 形式的 xyxy/score/class）。</summary>
    public bool End2End { get; }

    /// <summary>模型任务类型（detect / segment / classify / pose / obb）。</summary>
    public string Task { get; }

    /// <summary>训练时使用的输入尺寸；0 表示元数据未提供。</summary>
    public int PreferredInputSize { get; }

    /// <summary>模型固定的输入宽度，0 表示动态。</summary>
    public int InputWidth { get; }

    /// <summary>模型固定的输入高度，0 表示动态。</summary>
    public int InputHeight { get; }

    /// <summary>优先使用模型固定尺寸，动态维度回退到调用方请求值。</summary>
    public (int Width, int Height) ResolveInputSize(int requestedWidth, int requestedHeight)
        => (InputWidth > 0 ? InputWidth : requestedWidth, InputHeight > 0 ? InputHeight : requestedHeight);

    /// <summary>运行推理。outputName 为空时返回全部输出。</summary>
    public OnnxTensor[] Run(OnnxTensor input, string? outputName)
    {
        var named = NamedOnnxValue.CreateFromTensor(InputName, input.ToTensor());

        if (string.IsNullOrWhiteSpace(outputName))
        {
            using var all = Session.Run(new[] { named });
            return Snapshot(all);
        }

        using var single = Session.Run(new[] { named }, new[] { outputName });
        return Snapshot(single);
    }

    private static OnnxTensor[] Snapshot(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results)
    {
        var list = new OnnxTensor[results.Count];
        for (var i = 0; i < results.Count; i++)
        {
            var tensor = results[i].AsTensor<float>();
            list[i] = new OnnxTensor(results[i].Name, tensor.Dimensions.ToArray(), tensor.ToArray());
        }

        return list;
    }

    private IReadOnlyDictionary<string, string> ReadCustomMetadata()
    {
        try
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in Session.ModelMetadata.CustomMetadataMap)
            {
                map[pair.Key] = pair.Value;
            }

            return map;
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 解析 Ultralytics 写入的 names，例如 <c>{0: 'spring', 1: 'motor'}</c> 或
    /// <c>{"0": "spring"}</c>；缺失项用 class_N 补齐，保证索引连续。
    /// </summary>
    private static IReadOnlyList<string> ParseClassNames(IReadOnlyDictionary<string, string> metadata)
    {
        if (!metadata.TryGetValue("names", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        try
        {
            var pairs = new SortedDictionary<int, string>();
            foreach (Match match in Regex.Matches(raw, @"['""]?(\d+)['""]?\s*:\s*['""]([^'""]*)['""]"))
            {
                if (!int.TryParse(match.Groups[1].Value, out var index) || index < 0) continue;
                pairs[index] = match.Groups[2].Value;
            }

            if (pairs.Count == 0) return Array.Empty<string>();

            var names = new List<string>(pairs.Keys.Max() + 1);
            for (var i = 0; i <= pairs.Keys.Max(); i++)
            {
                names.Add(pairs.TryGetValue(i, out var name) && name.Length > 0 ? name : $"class_{i}");
            }

            return names;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static bool ParseBoolean(IReadOnlyDictionary<string, string> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)) return false;
        return value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
               || value.Trim() == "1";
    }

    private static string ParseText(IReadOnlyDictionary<string, string> metadata, string key)
        => metadata.TryGetValue(key, out var value) ? value.Trim() : string.Empty;

    private static int ParseInputSize(IReadOnlyDictionary<string, string> metadata)
    {
        if (!metadata.TryGetValue("imgsz", out var raw) || string.IsNullOrWhiteSpace(raw)) return 0;

        var match = Regex.Match(raw, @"\d+");
        return match.Success && int.TryParse(match.Value, out var size) && size >= 32 ? size : 0;
    }

    /// <summary>按名称取输出；名称不存在时回退到第一个输出。</summary>
    public static OnnxTensor First(OnnxTensor[] outputs, string? preferredName)
    {
        if (outputs.Length == 0)
        {
            throw new InvalidOperationException("模型没有返回任何输出。");
        }

        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            foreach (var output in outputs)
            {
                if (string.Equals(output.Name, preferredName, StringComparison.Ordinal))
                {
                    return output;
                }
            }
        }

        return outputs[0];
    }
}
