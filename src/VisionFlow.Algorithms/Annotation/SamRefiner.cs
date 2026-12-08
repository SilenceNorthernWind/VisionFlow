using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionFlow.Algorithms.Annotation;

/// <summary>SAM 框提示精修器。只修正边界，类别由调用方原样继承。</summary>
public interface ISamRefiner : IDisposable
{
    /// <summary>界面显示名称。</summary>
    string DisplayName { get; }

    /// <summary>实际使用的后端：SamSharp / OpenCV。</summary>
    string Backend { get; }

    /// <summary>是否真正加载了 SamSharp + libtorch。</summary>
    bool IsRealSam { get; }

    /// <summary>
    /// 可选：为同一张图连续执行框提示时预计算图像嵌入。
    /// 同一实例重复调用应复用结果，避免每个目标都重新编码整图。
    /// </summary>
    void Prepare(Mat bgr)
    {
    }

    /// <summary>以目标框为提示生成掩码；返回原图尺寸的 8UC1 二值掩码，失败返回 null。</summary>
    Mat? Refine(Mat bgr, Rect box);
}

/// <summary>
/// SAM 精修器工厂。默认自动发现 IntptrMax.SamSharp 程序集与本地 SAM 权重，
/// 通过反射加载，不要求用户在界面配置路径；运行库缺失时回退 OpenCV GrabCut。
/// </summary>
public static class SamRefinerFactory
{
    public static ISamRefiner Create(AnnotationInferenceOptions options, out string status)
    {
        if (!options.UseSam)
        {
            status = "已关闭 SAM 精修，使用 OpenCV GrabCut 回退。";
            return new OpenCvGrabCutRefiner(options.SamIterations);
        }

        var assemblyPath = SamRuntime.FindAssembly(options.SamAssemblyPath);
        if (!string.IsNullOrWhiteSpace(assemblyPath)) options.SamAssemblyPath = assemblyPath;

        var modelPath = SamRuntime.FindModel(options.SamModelPath);
        if (!string.IsNullOrWhiteSpace(modelPath)) options.SamModelPath = modelPath;

        if (string.IsNullOrWhiteSpace(assemblyPath))
        {
            status = "未检测到 SamSharp 运行库（SamSharp.dll）。请还原 NuGet 包 IntptrMax.SamSharp 后重新生成；"
                     + "当前已使用 OpenCV GrabCut 回退。";
            return new OpenCvGrabCutRefiner(options.SamIterations);
        }

        if (!SamRuntime.HasNativeRuntime())
        {
            status = "已找到 SamSharp.dll，但缺少 libtorch 原生库（LibTorchSharp.dll / torch_cpu.dll）。"
                     + "请确认以 win-x64 生成并还原 libtorch（默认 CUDA 版，或用 -p:UseCudaLibtorch=false 使用 CPU 版）；"
                     + "当前已使用 OpenCV GrabCut 回退。";
            return new OpenCvGrabCutRefiner(options.SamIterations);
        }

        if (string.IsNullOrWhiteSpace(modelPath))
        {
            status = "未找到本地 SAM 权重，已使用 OpenCV GrabCut 回退（可联网时首次使用会自动下载 MobileSAM）。";
            return new OpenCvGrabCutRefiner(options.SamIterations);
        }

        // 只有在确实缺少 CUDA 运行库时才主动降级，避免构造函数抛 “CUDA is not available”。
        // 默认构建引用 CUDA 版 libtorch；如以 -p:UseCudaLibtorch=false 生成，则是纯 CPU 运行库。
        string? cudaNotice = null;
        AnnotationDevice? deviceOverride = null;
        if (options.SamDevice == AnnotationDevice.Cuda && !SamRuntime.HasNvidiaGpu())
        {
            deviceOverride = AnnotationDevice.Cpu;
            cudaNotice = "未检测到 NVIDIA 显卡或驱动，CUDA 不可用；SAM 将使用 CPU 运行。";
        }
        else if (options.SamDevice == AnnotationDevice.Cuda && !SamRuntime.HasCudaRuntime())
        {
            deviceOverride = AnnotationDevice.Cpu;
            cudaNotice = SamRuntime.HasNvidiaGpu()
                ? "检测到 NVIDIA 显卡，但当前构建使用的是 CPU 版 libtorch（缺少 torch_cuda.dll），无法启用 CUDA；"
                  + "SAM 将使用 CPU 运行（功能正常，仅速度较慢）。如需 GPU 加速，请使用默认的 CUDA 版 libtorch 重新生成。"
                : "当前构建使用的是 CPU 版 libtorch（缺少 torch_cuda.dll），无法启用 CUDA；SAM 将使用 CPU 运行。";
        }

        if (SamSharpRefiner.TryCreate(options, out var real, out var message, deviceOverride))
        {
            // CUDA 版本存在（torch_cuda.dll 已就绪）不代表当前显卡能执行：
            // 随包的 libtorch 2.7.1 / CUDA 12.8 已包含 sm_120（RTX 50 系列）内核，
            // 但驱动过旧或其它架构不匹配仍可能在首次张量运算时报错。这里用一张小图做一次
            // 真实预热，失败就自动改用 CPU，避免后续每张图都静默返回空掩码。
            if (deviceOverride is null && options.SamDevice == AnnotationDevice.Cuda
                && real is SamSharpRefiner sharp && !sharp.TryWarmup(out var cudaError))
            {
                sharp.Dispose();
                if (SamSharpRefiner.TryCreate(options, out var cpuRefiner, out var cpuMessage,
                        AnnotationDevice.Cpu))
                {
                    status = $"CUDA 预热失败：{DescribeCudaFailure(cudaError)}。SAM 已自动改用 CPU 运行。 {cpuMessage}";
                    return cpuRefiner!;
                }

                status = $"CUDA 预热失败：{DescribeCudaFailure(cudaError)}；CPU 回退也失败，"
                         + "当前已使用 OpenCV GrabCut 回退。";
                return new OpenCvGrabCutRefiner(options.SamIterations);
            }

            status = string.IsNullOrWhiteSpace(cudaNotice) ? message : cudaNotice + " " + message;
            return real!;
        }

        status = string.IsNullOrWhiteSpace(cudaNotice) ? message : cudaNotice + " " + message;
        return new OpenCvGrabCutRefiner(options.SamIterations);
    }

    private static string DescribeCudaFailure(string error)
    {
        if (error.Contains("no kernel image", StringComparison.OrdinalIgnoreCase))
        {
            return "当前显卡架构（如 RTX 50 系列的 sm_120）缺少当前 libtorch 版本对应的 GPU 内核";
        }

        var line = error.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(line)) return "未知 CUDA 错误";
        return line.Length > 180 ? line[..180] + "…" : line;
    }
}

/// <summary>通过反射适配 IntptrMax.SamSharp 的薄封装，避免在编译期强依赖。</summary>
internal sealed class SamSharpRefiner : ISamRefiner
{
    private object? _instance;
    private readonly MethodInfo? _genericMethod;
    private readonly MethodInfo? _setImageMethod;
    private readonly MethodInfo? _predictMethod;
    private readonly Type? _samBoxType;
    private readonly Assembly? _skiaAssembly;
    private readonly Type? _skiaBitmapType;
    private readonly bool _native;
    private readonly string _device;
    private readonly string _modelName;

    // 只记录“上一次编码的是哪张图”的弱引用，避免把整幅图钉在内存里；
    // 用对象标识而不是裸指针，防止 Mat 释放后地址复用导致跳过重新编码。
    private WeakReference<Mat>? _preparedImage;
    private bool _disposed;

    private SamSharpRefiner(
        object instance,
        string device,
        string modelName,
        MethodInfo? genericMethod = null,
        MethodInfo? setImageMethod = null,
        MethodInfo? predictMethod = null,
        Type? samBoxType = null,
        Assembly? skiaAssembly = null,
        Type? skiaBitmapType = null)
    {
        _instance = instance;
        _device = device;
        _modelName = modelName;
        _genericMethod = genericMethod;
        _setImageMethod = setImageMethod;
        _predictMethod = predictMethod;
        _samBoxType = samBoxType;
        _skiaAssembly = skiaAssembly;
        _skiaBitmapType = skiaBitmapType;
        _native = setImageMethod is not null && predictMethod is not null
                  && samBoxType is not null && skiaBitmapType is not null;
    }

    public string DisplayName => $"SamSharp（{_device}）· {Path.GetFileNameWithoutExtension(_modelName)}";

    public string Backend => "SamSharp";

    public bool IsRealSam => true;

    public static bool TryCreate(AnnotationInferenceOptions options, out ISamRefiner? refiner, out string message,
        AnnotationDevice? deviceOverride = null)
    {
        refiner = null;
        message = string.Empty;

        try
        {
            if (string.IsNullOrWhiteSpace(options.SamModelPath) || !File.Exists(options.SamModelPath))
            {
                message = "SAM 模型文件不存在，已使用 OpenCV GrabCut 回退。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(options.SamAssemblyPath) || !File.Exists(options.SamAssemblyPath))
            {
                message = "SamSharp 程序集不存在，已使用 OpenCV GrabCut 回退。";
                return false;
            }

            var assembly = Assembly.LoadFrom(options.SamAssemblyPath);
            var requestedDevice = deviceOverride ?? options.SamDevice;
            var device = requestedDevice == AnnotationDevice.Cuda ? "CUDA" : "CPU";
            var modelName = Path.GetFileName(options.SamModelPath);

            if (TryCreateNative(assembly, options, device, modelName, out refiner, out message)) return true;

            foreach (var type in SafeTypes(assembly))
            {
                if (!type.IsClass || type.IsAbstract) continue;
                if (!type.Name.Contains("sam", StringComparison.OrdinalIgnoreCase)) continue;

                var instance = TryCreateInstance(type, options, device);
                if (instance is null) continue;

                var method = FindSegmentMethod(type);
                if (method is null)
                {
                    (instance as IDisposable)?.Dispose();
                    continue;
                }

                refiner = new SamSharpRefiner(instance, device, modelName, genericMethod: method);
                message = $"已加载 SamSharp（{device}），使用 {type.FullName}.{method.Name} 进行框提示精修。";
                return true;
            }

            message = string.IsNullOrWhiteSpace(message)
                ? "SamSharp 程序集中未找到可用的分割入口，已使用 OpenCV GrabCut 回退。"
                : message + " 已使用 OpenCV GrabCut 回退。";
            return false;
        }
        catch (Exception ex)
        {
            message = $"加载 SamSharp 失败：{ex.Message}，已使用 OpenCV GrabCut 回退。";
            return false;
        }
    }

    public void Prepare(Mat bgr)
    {
        if (bgr.Empty() || !_native) return;

        try
        {
            EnsurePrepared(bgr);
        }
        catch
        {
            // 单张图编码失败（显存/内存不足、原生库异常）时清空缓存，
            // 让后续目标走 Refine 的独立 try/catch，避免整批自动标注中断。
            _preparedImage = null;
        }
    }

    /// <summary>
    /// 用一张小图真实执行一次图像编码，验证当前设备（尤其是 CUDA）能否真正跑通。
    /// 只验证编码阶段，速度约几百毫秒；失败时返回底层异常信息。
    /// </summary>
    public bool TryWarmup(out string error)
    {
        error = string.Empty;
        try
        {
            using var mat = new Mat(64, 64, MatType.CV_8UC3, Scalar.All(24));
            EnsurePrepared(mat);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return false;
        }
        finally
        {
            _preparedImage = null;
        }
    }

    public Mat? Refine(Mat bgr, Rect box)
    {
        if (bgr.Empty() || _instance is null) return null;

        if (_native) return RefineNative(bgr, box);
        return RefineGeneric(bgr, box);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _preparedImage = null;

        var instance = _instance;
        _instance = null;
        if (instance is null) return;

        try
        {
            if (instance is IDisposable disposable)
            {
                disposable.Dispose();
            }
            else
            {
                // SamPredictor 未实现 IDisposable，但内部持有 TorchSharp Module。
                // 主动释放它可立即归还模型参数/图像嵌入占用的原生内存。
                var modelField = instance.GetType().GetField("model",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (modelField?.GetValue(instance) is IDisposable model) model.Dispose();
            }
        }
        catch
        {
            // 释放失败交给 GC 兜底，不影响界面流程。
        }
    }

    private Mat? RefineNative(Mat bgr, Rect box)
    {
        try
        {
            EnsurePrepared(bgr);

            var boxes = CreateSamBoxes(box);
            if (boxes is null) return null;

            var result = _predictMethod!.Invoke(_instance, new object?[] { null, boxes });
            return ConvertNativeResult(result, bgr.Size());
        }
        catch
        {
            _preparedImage = null;
            return null;
        }
    }

    /// <summary>同一张图只做一次 SetImage；SKBitmap 也只在确实需要编码时创建。</summary>
    private void EnsurePrepared(Mat bgr)
    {
        if (_preparedImage is not null && _preparedImage.TryGetTarget(out var prepared)
            && ReferenceEquals(prepared, bgr))
        {
            return;
        }

        Mat? converted = null;
        object? bitmap = null;
        try
        {
            var source = bgr;
            if (bgr.Channels() != 3)
            {
                converted = DnnModelSupportSafe.EnsureBgr(bgr);
                source = converted;
            }

            using var bgra = new Mat();
            Cv2.CvtColor(source, bgra, ColorConversionCodes.BGR2BGRA);

            bitmap = CreateSkiaBitmap(bgra);
            if (bitmap is null) throw new InvalidOperationException("无法创建 Skia 位图。");

            _setImageMethod!.Invoke(_instance, new[] { bitmap, (object)1024 });
            _preparedImage = new WeakReference<Mat>(bgr);
        }
        finally
        {
            (bitmap as IDisposable)?.Dispose();
            converted?.Dispose();
        }
    }

    private Mat? RefineGeneric(Mat bgr, Rect box)
    {
        try
        {
            if (_genericMethod is null) return null;

            var source = DnnModelSupportSafe.EnsureBgr(bgr);
            var args = BuildInvokeArguments(_genericMethod, source, box);
            if (args is null)
            {
                source.Dispose();
                return null;
            }

            var result = _genericMethod.Invoke(_instance, args);
            source.Dispose();
            var mask = ConvertResult(result, bgr.Size());
            return mask is null ? null : Normalize(mask, bgr.Size());
        }
        catch
        {
            return null;
        }
    }

    private static bool TryCreateNative(
        Assembly assembly,
        AnnotationInferenceOptions options,
        string device,
        string modelName,
        out ISamRefiner? refiner,
        out string message)
    {
        refiner = null;
        message = string.Empty;

        try
        {
            var predictorType = assembly.GetType("SamSharp.Utils.SamPredictor")
                                ?? SafeTypes(assembly).FirstOrDefault(type => type.Name == "SamPredictor");
            if (predictorType is null || !predictorType.IsClass) return false;

            var constructor = predictorType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(ctor =>
                {
                    var parameters = ctor.GetParameters();
                    return parameters.Length >= 1 && parameters[0].ParameterType == typeof(string);
                });
            if (constructor is null)
            {
                message = "SamSharp 中未找到 SamPredictor 构造函数。";
                return false;
            }

            var parameters = constructor.GetParameters();
            object?[] BuildArguments(string deviceName)
            {
                var values = new object?[parameters.Length];
                values[0] = options.SamModelPath;
                for (var i = 1; i < parameters.Length; i++)
                {
                    var parameter = parameters[i];
                    if (parameter.ParameterType.IsEnum)
                    {
                        values[i] = parameter.ParameterType.Name.Contains("Device", StringComparison.OrdinalIgnoreCase)
                            ? ParseEnum(parameter.ParameterType, deviceName)
                            : ParseEnum(parameter.ParameterType, "Float32");
                    }
                    else if (parameter.ParameterType == typeof(int))
                    {
                        values[i] = 1024;
                    }
                    else if (parameter.ParameterType == typeof(bool))
                    {
                        values[i] = false;
                    }
                    else if (parameter.HasDefaultValue)
                    {
                        values[i] = parameter.DefaultValue;
                    }
                    else
                    {
                        return null!;
                    }
                }

                return values;
            }

            var arguments = BuildArguments(device);
            if (arguments is null)
            {
                message = "SamSharp 构造函数包含无法自动填充的参数。";
                return false;
            }

            object instance;
            var actualDevice = device;
            try
            {
                instance = constructor.Invoke(arguments);
            }
            catch (Exception ex) when (device == "CUDA")
            {
                // 未安装 CUDA 版 libtorch 时自动退回 CPU，避免整个 SAM 精修不可用。
                actualDevice = "CPU";
                instance = constructor.Invoke(BuildArguments(actualDevice));
                message = $"CUDA 初始化失败（{ex.GetBaseException().Message}），已自动改用 CPU。";
            }

            var setImage = predictorType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(method => method.Name == "SetImage");
            var predict = predictorType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(method => method.Name == "Predict" && method.GetParameters().Length == 2);
            if (setImage is null || predict is null)
            {
                (instance as IDisposable)?.Dispose();
                message = "SamSharp 中未找到 SetImage/Predict 入口。";
                return false;
            }

            var boxParameter = predict.GetParameters()[1].ParameterType;
            var samBoxType = boxParameter.IsGenericType
                ? boxParameter.GetGenericArguments().FirstOrDefault()
                : null;

            var skiaAssembly = AppDomain.CurrentDomain.GetAssemblies()
                                   .FirstOrDefault(item => item.GetName().Name == "SkiaSharp")
                               ?? Assembly.Load("SkiaSharp");
            var skiaBitmapType = skiaAssembly.GetType("SkiaSharp.SKBitmap");

            if (samBoxType is null || skiaBitmapType is null)
            {
                (instance as IDisposable)?.Dispose();
                message = "SamSharp 依赖的 SamBox 或 SkiaSharp 类型不可用。";
                return false;
            }

            refiner = new SamSharpRefiner(instance, actualDevice, modelName, setImageMethod: setImage,
                predictMethod: predict, samBoxType: samBoxType, skiaAssembly: skiaAssembly,
                skiaBitmapType: skiaBitmapType);
            message = string.IsNullOrWhiteSpace(message)
                ? $"已加载 SamSharp（{actualDevice}），使用 {modelName} 进行框提示精修。"
                : message + $" 已加载 SamSharp（{actualDevice}），使用 {modelName} 进行框提示精修。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"初始化 SamSharp 失败：{ex.Message}";
            return false;
        }
    }

    private object? CreateSkiaBitmap(Mat bgra)
    {
        if (_skiaBitmapType is null || _skiaAssembly is null) return null;

        var colorType = _skiaAssembly.GetType("SkiaSharp.SKColorType");
        var alphaType = _skiaAssembly.GetType("SkiaSharp.SKAlphaType");
        if (colorType is null || alphaType is null) return null;

        var color = ParseEnum(colorType, "Bgra8888");
        var alpha = ParseEnum(alphaType, "Opaque");
        var constructor = _skiaBitmapType.GetConstructors()
            .FirstOrDefault(ctor =>
            {
                var parameters = ctor.GetParameters();
                return parameters.Length == 4
                       && parameters[0].ParameterType == typeof(int)
                       && parameters[1].ParameterType == typeof(int)
                       && parameters[2].ParameterType == colorType
                       && parameters[3].ParameterType == alphaType;
            });
        if (constructor is null) return null;

        var bitmap = constructor.Invoke(new object[] { bgra.Width, bgra.Height, color, alpha });
        var getPixels = _skiaBitmapType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(method => method.Name == "GetPixels" && method.GetParameters().Length == 0);
        if (getPixels?.Invoke(bitmap, null) is IntPtr pixels && pixels != IntPtr.Zero)
        {
            var length = bgra.Width * bgra.Height * 4;
            var buffer = new byte[length];
            Marshal.Copy(bgra.Data, buffer, 0, length);
            Marshal.Copy(buffer, 0, pixels, length);
        }

        return bitmap;
    }

    private IList? CreateSamBoxes(Rect box)
    {
        if (_samBoxType is null) return null;

        var constructor = _samBoxType.GetConstructor(new[] { typeof(int), typeof(int), typeof(int), typeof(int) });
        if (constructor is null) return null;

        var left = Math.Max(0, box.X);
        var top = Math.Max(0, box.Y);
        var right = Math.Max(left + 1, box.X + box.Width);
        var bottom = Math.Max(top + 1, box.Y + box.Height);

        var listType = typeof(List<>).MakeGenericType(_samBoxType);
        if (Activator.CreateInstance(listType) is not IList list) return null;
        list.Add(constructor.Invoke(new object[] { left, top, right, bottom }));
        return list;
    }

    private static Mat? ConvertNativeResult(object? result, Size size)
    {
        object? best = null;
        var bestScore = double.MinValue;

        if (result is IEnumerable outputs)
        {
            foreach (var output in outputs)
            {
                if (output is null) continue;
                var scoreValue = output.GetType().GetProperty("Precision")?.GetValue(output);
                var score = scoreValue is null ? 0d : Convert.ToDouble(scoreValue);
                if (score <= bestScore) continue;
                bestScore = score;
                best = output;
            }
        }

        if (best is null) return null;

        var mask = best.GetType().GetProperty("Mask")?.GetValue(best);
        return ConvertMaskObject(mask, size);
    }

    private static Mat? ConvertMaskObject(object? mask, Size size)
    {
        if (mask is Mat mat) return mat.Clone();

        if (mask is bool[,] matrix)
        {
            var width = matrix.GetLength(0);
            var height = matrix.GetLength(1);
            if (width <= 0 || height <= 0) return null;

            var bytes = new byte[width * height];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (matrix[x, y]) bytes[y * width + x] = 255;
                }
            }

            return FromBytes(bytes, width, height);
        }

        if (mask is bool[] booleans)
        {
            var bytes = new byte[booleans.Length];
            for (var i = 0; i < booleans.Length; i++) bytes[i] = booleans[i] ? (byte)255 : (byte)0;
            return FromBytes(bytes, Math.Max(1, size.Width), Math.Max(1, size.Height));
        }

        return ConvertResult(mask, size);
    }

    private static IEnumerable<Type> SafeTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(type => type is not null)!;
        }
        catch
        {
            return Array.Empty<Type>();
        }
    }

    private static object? TryCreateInstance(Type type, AnnotationInferenceOptions options, string device)
    {
        foreach (var constructor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            var parameters = constructor.GetParameters();
            if (parameters.Length > 4) continue;

            var args = new object?[parameters.Length];
            var ok = true;
            foreach (var (parameter, index) in parameters.Select((p, i) => (p, i)))
            {
                var target = parameter.ParameterType;
                if (target == typeof(string))
                {
                    args[index] = options.SamModelPath;
                }
                else if (target.IsEnum)
                {
                    args[index] = target.Name.Contains("Device", StringComparison.OrdinalIgnoreCase)
                        ? MatchEnum(target, device)
                        : ParseEnum(target, "Float32");
                }
                else if (target == typeof(bool))
                {
                    args[index] = device == "CUDA";
                }
                else if (target == typeof(int))
                {
                    args[index] = parameter.Name?.Contains("size", StringComparison.OrdinalIgnoreCase) == true
                        ? 1024
                        : 0;
                }
                else if (target == typeof(float) || target == typeof(double))
                {
                    args[index] = 0;
                }
                else if (parameter.HasDefaultValue)
                {
                    args[index] = parameter.DefaultValue;
                }
                else
                {
                    ok = false;
                    break;
                }
            }

            if (!ok) continue;

            try
            {
                return constructor.Invoke(args);
            }
            catch
            {
                // 尝试下一个构造函数。
            }
        }

        return null;
    }

    private static object MatchEnum(Type enumType, string device)
    {
        var names = Enum.GetNames(enumType);
        var match = names.FirstOrDefault(name =>
            name.Contains(device, StringComparison.OrdinalIgnoreCase)
            || (device == "CPU" && name.Contains("Cpu", StringComparison.OrdinalIgnoreCase)));
        if (match is not null) return Enum.Parse(enumType, match);

        var values = Enum.GetValues(enumType);
        return values.Length > 0 ? values.GetValue(0)! : Activator.CreateInstance(enumType)!;
    }

    private static object ParseEnum(Type enumType, string preferred)
    {
        var match = Enum.GetNames(enumType)
            .FirstOrDefault(name => name.Equals(preferred, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return Enum.Parse(enumType, match);

        var contains = Enum.GetNames(enumType)
            .FirstOrDefault(name => name.Contains(preferred, StringComparison.OrdinalIgnoreCase));
        if (contains is not null) return Enum.Parse(enumType, contains);

        var values = Enum.GetValues(enumType);
        return values.Length > 0 ? values.GetValue(0)! : Activator.CreateInstance(enumType)!;
    }

    private static MethodInfo? FindSegmentMethod(Type type)
    {
        return type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method => method.ReturnType != typeof(void))
            .Where(method =>
            {
                var name = method.Name;
                return name.Contains("Segment", StringComparison.OrdinalIgnoreCase)
                       || name.Contains("Predict", StringComparison.OrdinalIgnoreCase)
                       || name.Contains("Refine", StringComparison.OrdinalIgnoreCase)
                       || name.Contains("Mask", StringComparison.OrdinalIgnoreCase);
            })
            .Where(method =>
            {
                var parameters = method.GetParameters();
                return parameters.Length is >= 2 and <= 8
                       && parameters.Any(p => p.ParameterType == typeof(Mat));
            })
            .OrderBy(method => method.GetParameters().Length)
            .FirstOrDefault();
    }

    private static object?[]? BuildInvokeArguments(MethodInfo method, Mat image, Rect box)
    {
        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];

        for (var i = 0; i < parameters.Length; i++)
        {
            var type = parameters[i].ParameterType;
            if (type == typeof(Mat))
            {
                args[i] = image;
            }
            else if (type == typeof(Rect))
            {
                args[i] = box;
            }
            else if (type == typeof(float[]))
            {
                args[i] = new[] { (float)box.X, (float)box.Y, (float)box.Width, (float)box.Height };
            }
            else if (type == typeof(double[]))
            {
                args[i] = new[] { (double)box.X, (double)box.Y, box.Width, box.Height };
            }
            else if (type == typeof(Point))
            {
                args[i] = new Point(box.X, box.Y);
            }
            else if (type == typeof(Size))
            {
                args[i] = box.Size;
            }
            else if (type == typeof(string))
            {
                args[i] = string.Empty;
            }
            else if (type == typeof(bool))
            {
                args[i] = false;
            }
            else if (type == typeof(int))
            {
                args[i] = 0;
            }
            else if (type == typeof(float) || type == typeof(double))
            {
                args[i] = 0;
            }
            else if (type.IsEnum)
            {
                var values = Enum.GetValues(type);
                args[i] = values.Length > 0 ? values.GetValue(0) : Activator.CreateInstance(type);
            }
            else if (parameters[i].HasDefaultValue)
            {
                args[i] = parameters[i].DefaultValue;
            }
            else
            {
                return null;
            }
        }

        return args;
    }

    private static Mat? ConvertResult(object? result, Size size)
    {
        if (result is Mat mat) return mat.Clone();
        if (result is null) return null;

        var width = Math.Max(1, size.Width);
        var height = Math.Max(1, size.Height);

        if (result is bool[] booleans)
        {
            var bytes = new byte[booleans.Length];
            for (var i = 0; i < booleans.Length; i++) bytes[i] = booleans[i] ? (byte)255 : (byte)0;
            return FromBytes(bytes, width, height);
        }

        if (result is byte[] byteMask) return FromBytes(byteMask, width, height);

        if (result is float[] floats)
        {
            var bytes = new byte[floats.Length];
            for (var i = 0; i < floats.Length; i++) bytes[i] = floats[i] > 0.5f ? (byte)255 : (byte)0;
            return FromBytes(bytes, width, height);
        }

        return null;
    }

    private static Mat? FromBytes(byte[] data, int width, int height)
    {
        try
        {
            if (data.Length == width * height)
            {
                var mat = new Mat(height, width, MatType.CV_8UC1);
                Marshal.Copy(data, 0, mat.Data, data.Length);
                return mat;
            }

            // SAM 输出常为方形低分辨率掩码，按平方根还原后再缩放。
            var side = (int)Math.Round(Math.Sqrt(data.Length));
            if (side > 0 && side * side == data.Length)
            {
                var small = new Mat(side, side, MatType.CV_8UC1);
                Marshal.Copy(data, 0, small.Data, data.Length);
                var resized = new Mat();
                Cv2.Resize(small, resized, new Size(width, height), 0, 0, InterpolationFlags.Nearest);
                small.Dispose();
                return resized;
            }
        }
        catch
        {
            // ignored
        }

        return null;
    }

    private static Mat Normalize(Mat mask, Size target)
    {
        using (mask)
        {
            using var gray = mask.Channels() == 1
                ? mask.Clone()
                : ToGray(mask);
            using var binary = new Mat();
            Cv2.Threshold(gray, binary, 127, 255, ThresholdTypes.Binary);

            if (binary.Size() == target) return binary.Clone();

            var resized = new Mat();
            Cv2.Resize(binary, resized, target, 0, 0, InterpolationFlags.Nearest);
            return resized;
        }
    }

    private static Mat ToGray(Mat mask)
    {
        var gray = new Mat();
        Cv2.CvtColor(mask, gray, mask.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }
}

/// <summary>离线环境下的 SAM 替代：以目标框初始化 GrabCut，再做形态学清理。</summary>
public sealed class OpenCvGrabCutRefiner : ISamRefiner
{
    private const int WorkSize = 640;

    private readonly int _iterations;

    public OpenCvGrabCutRefiner(int iterations = 5)
    {
        _iterations = Math.Clamp(iterations, 1, 12);
    }

    public string DisplayName => "OpenCV GrabCut（SAM 回退）";

    public string Backend => "OpenCV";

    public bool IsRealSam => false;

    public Mat? Refine(Mat bgr, Rect box)
    {
        try
        {
            if (bgr.Empty()) return null;

            using var source = bgr.Channels() == 3 ? bgr.Clone() : EnsureBgr(bgr);
            var maxSide = Math.Max(source.Width, source.Height);
            var scale = maxSide > WorkSize ? WorkSize / (double)maxSide : 1d;

            var workWidth = Math.Max(1, (int)Math.Round(source.Width * scale));
            var workHeight = Math.Max(1, (int)Math.Round(source.Height * scale));

            using var work = new Mat();
            if (scale < 1d)
            {
                Cv2.Resize(source, work, new Size(workWidth, workHeight), 0, 0, InterpolationFlags.Area);
            }
            else
            {
                source.CopyTo(work);
            }

            var rect = new Rect(
                Math.Clamp((int)Math.Round(box.X * scale), 1, Math.Max(1, workWidth - 2)),
                Math.Clamp((int)Math.Round(box.Y * scale), 1, Math.Max(1, workHeight - 2)),
                Math.Max(2, (int)Math.Round(box.Width * scale)),
                Math.Max(2, (int)Math.Round(box.Height * scale)));

            rect.Width = Math.Min(rect.Width, workWidth - rect.X);
            rect.Height = Math.Min(rect.Height, workHeight - rect.Y);
            if (rect.Width < 4 || rect.Height < 4) return null;

            using var mask = new Mat(work.Size(), MatType.CV_8UC1, Scalar.All(0));
            using var background = new Mat();
            using var foreground = new Mat();
            Cv2.GrabCut(work, mask, rect, background, foreground, _iterations, GrabCutModes.InitWithRect);

            using var sureForeground = new Mat();
            using var probableForeground = new Mat();
            Cv2.InRange(mask, new Scalar(1), new Scalar(1), sureForeground);
            Cv2.InRange(mask, new Scalar(3), new Scalar(3), probableForeground);

            using var combined = new Mat();
            Cv2.BitwiseOr(sureForeground, probableForeground, combined);

            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
            Cv2.MorphologyEx(combined, combined, MorphTypes.Close, kernel);
            Cv2.MorphologyEx(combined, combined, MorphTypes.Open, kernel);

            if (Cv2.CountNonZero(combined) < 16) return null;

            if (scale < 1d)
            {
                var full = new Mat();
                Cv2.Resize(combined, full, source.Size(), 0, 0, InterpolationFlags.Nearest);
                return full;
            }

            return combined.Clone();
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
    }

    private static Mat EnsureBgr(Mat source)
    {
        var color = new Mat();
        Cv2.CvtColor(source, color,
            source.Channels() == 4 ? ColorConversionCodes.BGRA2BGR : ColorConversionCodes.GRAY2BGR);
        return color;
    }
}

/// <summary>轻量适配，避免在反射路径中额外引用工作流节点基类。</summary>
internal static class DnnModelSupportSafe
{
    public static Mat EnsureBgr(Mat source)
    {
        if (source.Channels() == 3) return source.Clone();

        var color = new Mat();
        Cv2.CvtColor(source, color,
            source.Channels() == 4 ? ColorConversionCodes.BGRA2BGR : ColorConversionCodes.GRAY2BGR);
        return color;
    }
}
