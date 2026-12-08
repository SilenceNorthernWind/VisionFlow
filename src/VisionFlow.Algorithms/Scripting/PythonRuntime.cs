using System.Diagnostics;
using System.Text;

namespace VisionFlow.Algorithms.Scripting;

/// <summary>
/// 定位本机可用的 Python 解释器并读取版本。
/// 节点参数留空或填 python/auto 时优先使用环境变量 VISIONFLOW_PYTHON，
/// 其次是随程序放置的 Python 3.13（tools\Python313）与常见 3.13 安装目录，
/// 然后才回退到 PATH 与其他版本，保证第三方库轮子兼容性。
/// </summary>
public static class PythonRuntime
{
    private static readonly Lazy<string?> VersionLazy = new(DetectVersionCore);
    private static readonly Lazy<string> DefaultInterpreterLazy = new(ResolveCore);

    /// <summary>当前检测到的 Python 版本文本，例如 "Python 3.14.6"；未安装时为 null。</summary>
    public static string? Version => VersionLazy.Value;

    /// <summary>默认解释器路径或命令名。</summary>
    public static string DefaultInterpreter => DefaultInterpreterLazy.Value;

    public static string Resolve(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && !IsAuto(configured))
        {
            return configured.Trim();
        }

        return DefaultInterpreter;
    }

    private static bool IsAuto(string value)
    {
        var text = value.Trim();
        return text.Equals("auto", StringComparison.OrdinalIgnoreCase)
               || text.Equals("automatic", StringComparison.OrdinalIgnoreCase)
               || text.Equals("python", StringComparison.OrdinalIgnoreCase)
               || text.Equals("python3", StringComparison.OrdinalIgnoreCase)
               || text.Equals("自动", StringComparison.Ordinal);
    }

    private static string ResolveCore()
    {
        var configured = Environment.GetEnvironmentVariable("VISIONFLOW_PYTHON");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        // 优先使用随应用/仓库放置的 Python 3.13（tools\Python313），
        // 该版本第三方库轮子最齐全，兼容性最好。
        foreach (var candidate in BundledCandidates())
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var candidate in Python313Candidates())
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // PATH 中若有多个 Python，优先 3.13。
        foreach (var name in new[] { "python.exe", "python3.exe" })
        {
            foreach (var path in AllOnPath(name))
            {
                if (path.Contains("313", StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }
            }
        }

        foreach (var name in new[] { "python.exe", "python3.exe" })
        {
            if (FindOnPath(name) is { } path)
            {
                return path;
            }
        }

        foreach (var root in CandidateRoots())
        {
            try
            {
                if (!Directory.Exists(root)) continue;

                var candidate = Directory
                    .EnumerateDirectories(root, "Python*", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                    .Select(d => Path.Combine(d, "python.exe"))
                    .FirstOrDefault(File.Exists);

                if (candidate is not null)
                {
                    return candidate;
                }
            }
            catch
            {
                // 目录不可访问时继续尝试其他位置。
            }
        }

        return "python";
    }

    private static IEnumerable<string> BundledCandidates()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "tools", "Python313", "python.exe");
        yield return Path.Combine(AppContext.BaseDirectory, "Python313", "python.exe");
        yield return Path.Combine(Directory.GetCurrentDirectory(), "tools", "Python313", "python.exe");

        // 开发/调试时程序位于 bin\Debug\net10.0，向上若干级可回到仓库根目录。
        DirectoryInfo? directory;
        try
        {
            directory = new DirectoryInfo(AppContext.BaseDirectory);
        }
        catch
        {
            yield break;
        }

        for (var i = 0; i < 6 && directory is not null; i++)
        {
            yield return Path.Combine(directory.FullName, "tools", "Python313", "python.exe");
            directory = directory.Parent;
        }
    }

    private static IEnumerable<string> Python313Candidates()
    {
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Python", "Python313", "python.exe");
        yield return @"C:\Python313\python.exe";
        yield return @"C:\Program Files\Python313\python.exe";
        yield return @"C:\Program Files (x86)\Python313\python.exe";
    }

    private static IEnumerable<string> AllOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            yield break;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate;
            try
            {
                candidate = Path.Combine(directory.Trim(), fileName);
            }
            catch
            {
                continue;
            }

            if (File.Exists(candidate))
            {
                yield return candidate;
            }
        }
    }

    private static IEnumerable<string> CandidateRoots()
    {
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Python");

        yield return @"C:\";
        yield return @"C:\Program Files";
        yield return @"C:\Program Files (x86)";
    }

    private static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim(), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // 忽略非法 PATH 片段。
            }
        }

        return null;
    }

    private static string? DetectVersionCore()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = DefaultInterpreter,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            var text = (process.StandardOutput.ReadToEnd() + " " + process.StandardError.ReadToEnd()).Trim();
            if (!process.WaitForExit(4000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 进程可能已退出。
                }
            }

            return string.IsNullOrWhiteSpace(text) ? null : text.Replace(Environment.NewLine, " ").Trim();
        }
        catch
        {
            return null;
        }
    }
}