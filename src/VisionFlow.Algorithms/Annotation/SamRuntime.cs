using System.Net.Http;

namespace VisionFlow.Algorithms.Annotation;

/// <summary>SAM 运行库与模型的本地发现、默认模型下载。</summary>
public static class SamRuntime
{
    /// <summary>默认 MobileSAM 权重（约 40 MB），与 SamSharp 的 ViT-T 适配。</summary>
    public const string DefaultModelUrl =
        "https://raw.githubusercontent.com/ChaoningZhang/MobileSAM/master/weights/mobile_sam.pt";

    public const string DefaultModelFileName = "mobile_sam.pt";

    private static readonly string[] ModelNames =
    {
        "mobile_sam.pt",
        "sam_vit_b_01ec64.pth",
        "sam_vit_l_0b3195.pth",
        "sam_vit_h_4b8939.pth"
    };

    /// <summary>程序集搜索路径，按优先级排列。</summary>
    public static IReadOnlyList<string> AssemblyProbeDirectories
    {
        get
        {
            var list = new List<string>();
            Add(list, AppContext.BaseDirectory);
            Add(list, Path.Combine(AppContext.BaseDirectory, "sam"));
            Add(list, Path.Combine(AppContext.BaseDirectory, "lib"));
            Add(list, Path.Combine(AppContext.BaseDirectory, "plugins"));
            Add(list, Path.Combine(AppContext.BaseDirectory, "models", "sam"));
            Add(list, Directory.GetCurrentDirectory());
            Add(list, LocalModelDirectory);
            Add(list, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VisionFlow", "sam"));
            return list;
        }
    }

    /// <summary>模型搜索路径，按优先级排列。</summary>
    public static IReadOnlyList<string> ModelProbeDirectories
    {
        get
        {
            var list = new List<string>();
            Add(list, Path.Combine(AppContext.BaseDirectory, "models", "sam"));
            Add(list, Path.Combine(AppContext.BaseDirectory, "models"));
            Add(list, Path.Combine(AppContext.BaseDirectory, "sam"));
            Add(list, Path.Combine(Directory.GetCurrentDirectory(), "models", "sam"));
            Add(list, LocalModelDirectory);
            return list;
        }
    }

    /// <summary>用户级模型目录：%LocalAppData%/VisionFlow/models/sam。</summary>
    public static string LocalModelDirectory
    {
        get
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root)) root = Path.GetTempPath();
            return Path.Combine(root, "VisionFlow", "models", "sam");
        }
    }

    public static string? FindAssembly(string? preferredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredPath) && File.Exists(preferredPath))
        {
            // 旧工程可能保存了 NuGet 缓存里的官方 SamSharp 路径；该版本与 TorchSharp 0.105.2
            // 的 interpolate 签名不兼容，会返回空掩码。程序目录自带补丁版时优先使用它。
            if (preferredPath.Contains("intptrmax.samsharp", StringComparison.OrdinalIgnoreCase))
            {
                var bundled = Path.Combine(AppContext.BaseDirectory, "SamSharp.dll");
                if (File.Exists(bundled)) return bundled;
            }
            return preferredPath;
        }

        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => assembly.GetName().Name is "SamSharp"
                && !string.IsNullOrWhiteSpace(assembly.Location));
        if (loaded is not null) return loaded.Location;

        foreach (var directory in AssemblyProbeDirectories)
        {
            var candidate = Path.Combine(directory, "SamSharp.dll");
            if (File.Exists(candidate)) return candidate;
        }

        return FindInNuGetCache();
    }

    /// <summary>libtorch 原生库是否就绪（LibTorchSharp.dll + torch_cpu.dll）。</summary>
    public static bool HasNativeRuntime()
    {
        foreach (var directory in AssemblyProbeDirectories)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) continue;
            if (File.Exists(Path.Combine(directory, "LibTorchSharp.dll"))
                && File.Exists(Path.Combine(directory, "torch_cpu.dll")))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 是否存在 CUDA 版 libtorch（torch_cuda.dll + cudart64*.dll）。
    /// CUDA 运行库被拆成多个 NuGet 分片时，torch_cuda 与 cudart 可能不在同一目录，
    /// 因此这里按目录集合累积判断；程序输出目录中两者通常已平铺在一起。
    /// </summary>
    public static bool HasCudaRuntime()
    {
        var hasTorchCuda = false;
        var hasCudart = false;

        foreach (var directory in NativeProbeDirectories())
        {
            try
            {
                if (!Directory.Exists(directory)) continue;
                if (!hasTorchCuda && File.Exists(Path.Combine(directory, "torch_cuda.dll")))
                {
                    hasTorchCuda = true;
                }

                if (!hasCudart && Directory.EnumerateFiles(directory, "cudart64*.dll").Any())
                {
                    hasCudart = true;
                }

                if (hasTorchCuda && hasCudart) return true;
            }
            catch
            {
                // 目录不可读时继续尝试下一个位置。
            }
        }

        return hasTorchCuda && hasCudart;
    }

    /// <summary>机器上是否安装了 NVIDIA 驱动（用于区分“没有显卡”和“只有 CPU 版运行时”）。</summary>
    public static bool HasNvidiaGpu()
    {
        try
        {
            var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (!string.IsNullOrWhiteSpace(system32)
                && File.Exists(Path.Combine(system32, "nvidia-smi.exe")))
            {
                return true;
            }
        }
        catch
        {
            // 忽略系统目录探测失败。
        }

        try
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles)
                && File.Exists(Path.Combine(programFiles, "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe")))
            {
                return true;
            }
        }
        catch
        {
            // 忽略程序目录探测失败。
        }

        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CUDA_PATH"));
    }

    /// <summary>返回一段用于界面诊断的运行库状态描述。</summary>
    public static string DescribeRuntime(string? preferredPath = null)
    {
        var assembly = FindAssembly(preferredPath);
        if (string.IsNullOrWhiteSpace(assembly)) return "未找到 SamSharp.dll";
        if (!HasNativeRuntime()) return $"已找到 SamSharp.dll，但缺少 libtorch 原生库（{Path.GetDirectoryName(assembly)}）";
        var backend = HasCudaRuntime() ? "libtorch CUDA" : "libtorch CPU";
        return $"SamSharp · {backend} 就绪（{Path.GetDirectoryName(assembly)}）";
    }

    /// <summary>原生库可能所在的目录：程序目录、SamSharp 所在目录与 NuGet 缓存运行时目录。</summary>
    private static IEnumerable<string> NativeProbeDirectories()
    {
        foreach (var directory in AssemblyProbeDirectories)
        {
            yield return directory;
        }

        var assembly = FindAssembly();
        if (!string.IsNullOrWhiteSpace(assembly))
        {
            var directory = Path.GetDirectoryName(assembly);
            if (!string.IsNullOrWhiteSpace(directory)) yield return directory;
        }

        var roots = new[]
        {
            Environment.GetEnvironmentVariable("NUGET_PACKAGES"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages")
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;

            IEnumerable<string> packageRoots;
            try
            {
                if (!Directory.Exists(root)) continue;
                packageRoots = Directory.EnumerateDirectories(root, "libtorch-*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (var packageRoot in packageRoots)
            {
                string? runtimeDirectory = null;
                try
                {
                    runtimeDirectory = Directory.EnumerateDirectories(packageRoot, "runtimes", SearchOption.AllDirectories)
                        .SelectMany(dir => Directory.EnumerateDirectories(dir, "win-x64", SearchOption.TopDirectoryOnly))
                        .FirstOrDefault();
                }
                catch
                {
                    // 缓存目录不可读时忽略。
                }

                if (!string.IsNullOrWhiteSpace(runtimeDirectory)) yield return runtimeDirectory;
            }
        }
    }

    public static string? FindModel(string? preferredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredPath) && File.Exists(preferredPath)) return preferredPath;

        foreach (var directory in ModelProbeDirectories)
        {
            if (!Directory.Exists(directory)) continue;

            foreach (var name in ModelNames)
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate)) return candidate;
            }

            try
            {
                var any = Directory.EnumerateFiles(directory, "*.pt", SearchOption.TopDirectoryOnly)
                    .Concat(Directory.EnumerateFiles(directory, "*.pth", SearchOption.TopDirectoryOnly))
                    .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (any is not null) return any;
            }
            catch
            {
                // 目录不可读时继续尝试下一个位置。
            }
        }

        return null;
    }

    /// <summary>确保本地存在可用的 SAM 权重；缺失时下载默认 MobileSAM。</summary>
    public static async Task<SamProvisionResult> EnsureModelAsync(
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var existing = FindModel();
        if (existing is not null)
        {
            return new SamProvisionResult(true, existing, $"已找到本地 SAM 模型：{Path.GetFileName(existing)}");
        }

        try
        {
            Directory.CreateDirectory(LocalModelDirectory);
            var target = Path.Combine(LocalModelDirectory, DefaultModelFileName);
            var temporary = target + ".part";

            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            using var response = await client.GetAsync(DefaultModelUrl, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? -1;
            var received = 0L;

            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                             64 * 1024, true))
            {
                var buffer = new byte[1024 * 1024];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    received += read;
                    if (total > 0) progress?.Report((double)received / total);
                }
            }

            if (File.Exists(target)) File.Delete(target);
            File.Move(temporary, target);
            progress?.Report(1);
            return new SamProvisionResult(true, target, $"已下载默认 SAM 模型：{DefaultModelFileName}");
        }
        catch (OperationCanceledException)
        {
            return new SamProvisionResult(false, null, "SAM 模型下载已取消。");
        }
        catch (Exception ex)
        {
            return new SamProvisionResult(false, null, $"SAM 模型下载失败：{ex.Message}");
        }
    }

    private static string? FindInNuGetCache()
    {
        var roots = new[]
        {
            Environment.GetEnvironmentVariable("NUGET_PACKAGES"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages")
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;

            var packageRoot = Path.Combine(root, "intptrmax.samsharp");
            if (!Directory.Exists(packageRoot)) continue;

            try
            {
                return Directory.EnumerateFiles(packageRoot, "SamSharp.dll", SearchOption.AllDirectories)
                    .OrderByDescending(file => file, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            }
            catch
            {
                // 缓存目录不可读时忽略。
            }
        }

        return null;
    }

    private static void Add(ICollection<string> list, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        if (!list.Contains(directory, StringComparer.OrdinalIgnoreCase)) list.Add(directory);
    }
}

public sealed record SamProvisionResult(bool Success, string? ModelPath, string Message);
