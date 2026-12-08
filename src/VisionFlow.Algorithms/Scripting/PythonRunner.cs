using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Scripting;

public sealed class PythonExecutionResult
{
    public bool Success { get; init; }

    public string? Error { get; init; }

    public string StdOut { get; init; } = string.Empty;

    public string StdErr { get; init; } = string.Empty;

    public Dictionary<string, object?> Outputs { get; init; }
        = new(StringComparer.OrdinalIgnoreCase);

    public object? ReturnValue { get; set; }

    public List<string> Logs { get; init; } = new();

    public Dictionary<string, double> Metrics { get; init; }
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本次脚本实际使用的运行目录（含 driver.py / input.json）。</summary>
    public string WorkingDirectory { get; init; } = string.Empty;
}

/// <summary>
/// 用外部 Python 解释器运行脚本：输入通过 JSON + 临时 PNG 传入，脚本通过 ctx.set_output 写回，
/// C# 侧再把输出（含图像路径/Base64）还原成工作流可用的对象。
/// </summary>
public static class PythonRunner
{
    private const string DriverScript = """
import base64, contextlib, io, json, os, sys, traceback

base = os.path.dirname(os.path.abspath(__file__))

# 把脚本运行目录、驱动目录以及用户配置的包目录都加入 sys.path。
# 直接执行 python driver.py 时 sys.path[0] 只有 driver.py 所在目录，
# 当前工作目录不会自动加入，放在工作目录里的自建模块会报 ModuleNotFoundError。
# 嵌入式发行版带有 python313._pth 时处于隔离模式，PYTHONPATH 会被完全忽略，
# 因此统一通过 VISIONFLOW_PYTHON_PATHS 传入并逐个插入 sys.path。
_extra_paths = []
for _raw in os.environ.get('VISIONFLOW_PYTHON_PATHS', '').split(';'):
    if _raw.strip():
        _extra_paths.append(_raw.strip())
_extra_paths.append(os.getcwd())
_extra_paths.append(base)
for _extra in reversed(_extra_paths):
    try:
        _abs = os.path.abspath(_extra)
    except Exception:
        continue
    if os.path.isdir(_abs) and _abs not in sys.path:
        sys.path.insert(0, _abs)

with open(os.path.join(base, 'input.json'), 'r', encoding='utf-8') as f:
    request = json.load(f)

class Ctx:
    def __init__(self, inputs, images):
        self.inputs = inputs
        self.images = images
        self.outputs = {}
        self.logs = []
        self.metrics = {}

    def get_input(self, name, default=None):
        if name in self.images:
            return self.images[name]
        return self.inputs.get(name, default)

    def get_image_path(self, name):
        return self.images.get(name)

    def set_output(self, name, value):
        self.outputs[name] = value

    def set_metric(self, name, value):
        try:
            self.metrics[name] = float(value)
        except Exception:
            pass

    def log(self, *args):
        self.logs.append(' '.join(str(a) for a in args))

ctx = Ctx(request.get('inputs', {}), request.get('images', {}))
buffer = io.StringIO()

def plain(value):
    if value is None or isinstance(value, (str, int, float, bool)):
        return value
    try:
        return float(value)
    except Exception:
        return str(value)

try:
    code_path = os.path.join(base, 'user_script.py')
    with open(code_path, 'r', encoding='utf-8') as f:
        code = f.read()
    scope = {'ctx': ctx, '__name__': '__main__', '__file__': code_path}
    with contextlib.redirect_stdout(buffer):
        exec(compile(code, 'user_script.py', 'exec'), scope)
        result = scope.get('result', None)
        if result is None and callable(scope.get('run')):
            result = scope['run'](ctx)

    payload = {
        'ok': True,
        'outputs': {k: plain(v) for k, v in ctx.outputs.items()},
        'result': plain(result),
        'logs': ctx.logs + ([buffer.getvalue()] if buffer.getvalue().strip() else []),
        'metrics': ctx.metrics
    }
except Exception as ex:
    payload = {
        'ok': False,
        'error': '%s\n运行目录: %s\n解释器: %s\nPython 搜索路径:\n%s' % (
            ex, os.getcwd(), sys.executable,
            '\n'.join('  ' + p for p in sys.path)),
        'trace': traceback.format_exc(),
        'logs': ctx.logs + ([buffer.getvalue()] if buffer.getvalue().strip() else []),
        'metrics': ctx.metrics
    }

with open(os.path.join(base, 'output.json'), 'w', encoding='utf-8') as f:
    json.dump(payload, f, ensure_ascii=False)
""";

    /// <summary>
    /// 默认运行根目录：%AppData%\VisionFlow\python。
    /// 放在固定位置而不是随机临时目录，用户可以直接打开查看 driver.py 与输入输出，
    /// 也能把自建模块放到这里后直接 import。
    /// </summary>
    public static string DefaultWorkingDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VisionFlow",
        "python");

    /// <summary>把节点参数里的工作目录解析为实际目录；留空时使用 <see cref="DefaultWorkingDirectory"/>。</summary>
    public static string ResolveWorkingDirectory(string? configured)
        => string.IsNullOrWhiteSpace(configured) ? DefaultWorkingDirectory : configured.Trim().Trim('"');

    public static async Task<PythonExecutionResult> RunAsync(
        string pythonPath,
        string script,
        IReadOnlyDictionary<string, object?> inputs,
        IReadOnlyDictionary<string, Mat>? images,
        int timeoutMs,
        string? workingDirectory,
        CancellationToken cancellationToken,
        IEnumerable<string>? extraPaths = null)
    {
        var runRoot = ResolveWorkingDirectory(workingDirectory);
        var directory = Path.Combine(
            runRoot,
            "run_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture)
                  + "_" + Guid.NewGuid().ToString("N")[..6]);

        // 成功时清理本次运行目录；失败时保留，方便按报错里的路径找到 driver.py 和输入。
        var keepDirectory = false;

        try
        {
            Directory.CreateDirectory(directory);
            CleanupOldRuns(runRoot);

            var imagePayload = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var plainInputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            foreach (var (key, value) in inputs)
            {
                if (value is Mat mat)
                {
                    var imagePath = Path.Combine(directory, $"input_{Sanitize(key)}.png");
                    Cv2.ImWrite(imagePath, mat);
                    imagePayload[key] = imagePath;
                    continue;
                }

                if (value is IImagePayload payload && payload is OpenCvImagePayload openCv)
                {
                    var imagePath = Path.Combine(directory, $"input_{Sanitize(key)}.png");
                    Cv2.ImWrite(imagePath, openCv.Mat);
                    imagePayload[key] = imagePath;
                    continue;
                }

                plainInputs[key] = ToJsonValue(value);
            }

            if (images is not null)
            {
                foreach (var (key, mat) in images)
                {
                    var imagePath = Path.Combine(directory, $"input_{Sanitize(key)}.png");
                    Cv2.ImWrite(imagePath, mat);
                    imagePayload[key] = imagePath;
                }
            }

            var request = new Dictionary<string, object?>
            {
                ["inputs"] = plainInputs,
                ["images"] = imagePayload
            };

            await File.WriteAllTextAsync(
                Path.Combine(directory, "input.json"),
                JsonSerializer.Serialize(request, JsonOptions),
                Utf8NoBom,
                cancellationToken).ConfigureAwait(false);

            await File.WriteAllTextAsync(
                Path.Combine(directory, "user_script.py"),
                script ?? string.Empty,
                Utf8NoBom,
                cancellationToken).ConfigureAwait(false);

            await File.WriteAllTextAsync(
                Path.Combine(directory, "driver.py"),
                DriverScript,
                Utf8NoBom,
                cancellationToken).ConfigureAwait(false);

            var startInfo = new ProcessStartInfo
            {
                FileName = PythonRuntime.Resolve(pythonPath),
                Arguments = "driver.py",
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            ApplySearchPaths(startInfo, directory, runRoot, extraPaths);

            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                {
                    keepDirectory = true;
                    return Failure("无法启动 Python 进程。", directory);
                }
            }
            catch (Exception ex)
            {
                keepDirectory = true;
                return Failure($"无法启动 Python（{startInfo.FileName}）：{ex.Message}", directory);
            }

            var stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var exitTask = process.WaitForExitAsync(cancellationToken);

            var timeout = Task.Delay(Math.Max(100, timeoutMs), cancellationToken);
            if (await Task.WhenAny(exitTask, timeout).ConfigureAwait(false) != exitTask)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 进程可能已退出。
                }

                keepDirectory = true;
                return Failure($"Python 脚本执行超时（{timeoutMs} ms）。", directory);
            }

            await exitTask.ConfigureAwait(false);
            var stdOut = await stdOutTask.ConfigureAwait(false);
            var stdErr = await stdErrTask.ConfigureAwait(false);

            var outputPath = Path.Combine(directory, "output.json");
            if (!File.Exists(outputPath))
            {
                keepDirectory = true;
                return new PythonExecutionResult
                {
                    Success = false,
                    Error = $"Python 未生成结果文件。{Environment.NewLine}{stdErr}".Trim(),
                    StdOut = stdOut,
                    StdErr = stdErr,
                    WorkingDirectory = directory
                };
            }

            var json = await File.ReadAllTextAsync(outputPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var success = root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;

            var result = new PythonExecutionResult
            {
                Success = success,
                Error = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    ? error.GetString()
                    : null,
                StdOut = stdOut,
                StdErr = stdErr,
                WorkingDirectory = directory
            };

            if (root.TryGetProperty("logs", out var logs) && logs.ValueKind == JsonValueKind.Array)
            {
                foreach (var log in logs.EnumerateArray())
                {
                    if (log.ValueKind == JsonValueKind.String)
                    {
                        result.Logs.Add(log.GetString() ?? string.Empty);
                    }
                }
            }

            if (root.TryGetProperty("metrics", out var metrics) && metrics.ValueKind == JsonValueKind.Object)
            {
                foreach (var metric in metrics.EnumerateObject())
                {
                    if (metric.Value.ValueKind == JsonValueKind.Number)
                    {
                        result.Metrics[metric.Name] = metric.Value.GetDouble();
                    }
                }
            }

            if (root.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in outputs.EnumerateObject())
                {
                    var value = property.Value;
                    result.Outputs[property.Name] = value.ValueKind switch
                    {
                        JsonValueKind.String => value.GetString(),
                        JsonValueKind.Number => value.GetDouble(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => null
                    };
                }
            }

            if (root.TryGetProperty("result", out var returnValue))
            {
                result.ReturnValue = returnValue.ValueKind switch
                {
                    JsonValueKind.String => returnValue.GetString(),
                    JsonValueKind.Number => returnValue.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                };
            }

            // 图像输出：支持脚本写回 PNG 路径或 Base64 数据。
            foreach (var key in result.Outputs.Keys.ToList())
            {
                if (result.Outputs[key] is not string text) continue;

                var mat = TryLoadImage(text);
                if (mat is not null)
                {
                    result.Outputs[key] = new OpenCvImagePayload(mat);
                }
            }

            if (!success)
            {
                keepDirectory = true;
                var trace = root.TryGetProperty("trace", out var traceValue) ? traceValue.GetString() : null;
                result = new PythonExecutionResult
                {
                    Success = false,
                    Error = result.Error,
                    StdOut = stdOut,
                    StdErr = string.IsNullOrWhiteSpace(trace) ? stdErr : trace!,
                    Outputs = result.Outputs,
                    Logs = result.Logs,
                    Metrics = result.Metrics,
                    WorkingDirectory = directory
                };
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            keepDirectory = true;
            throw;
        }
        catch (Exception ex)
        {
            keepDirectory = true;
            return Failure($"Python 执行失败：{ex.Message}", directory);
        }
        finally
        {
            if (!keepDirectory)
            {
                try
                {
                    if (Directory.Exists(directory))
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                }
                catch
                {
                    // 运行目录清理失败不影响结果。
                }
            }
        }
    }

    /// <summary>只清理自己生成的 run_* 目录，保留最近 30 次，避免运行目录无限堆积。</summary>
    private static void CleanupOldRuns(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;

            foreach (var dir in new DirectoryInfo(root)
                         .GetDirectories("run_*")
                         .OrderByDescending(d => d.CreationTimeUtc)
                         .Skip(30))
            {
                try
                {
                    dir.Delete(recursive: true);
                }
                catch
                {
                    // 目录被占用时下次再清理。
                }
            }
        }
        catch
        {
            // 清理失败不影响本次运行。
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Python 的 json 模块不接受 UTF-8 BOM，脚本与请求文件必须写为无 BOM 的 UTF-8。
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static PythonExecutionResult Failure(string message, string? workingDirectory = null)
        => new() { Success = false, Error = message, WorkingDirectory = workingDirectory ?? string.Empty };

    /// <summary>
    /// 把用户填写的路径列表拆成独立目录：支持分号、竖线、换行分隔，自动去引号与空项。
    /// </summary>
    public static IEnumerable<string> SplitPaths(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;

        foreach (var part in text.Split(
                     new[] { ';', '|', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = part.Trim().Trim('"').Trim();
            if (candidate.Length > 0) yield return candidate;
        }
    }

    /// <summary>
    /// 把用户配置的第三方包目录（site-packages / 自定义库目录）、运行目录与脚本根目录
    /// 合并进 PYTHONPATH；嵌入式 Python 带 ._pth 时 PYTHONPATH 不生效，
    /// 所以同时写入 VISIONFLOW_PYTHON_PATHS，由 driver.py 逐个插入 sys.path。
    /// </summary>
    private static void ApplySearchPaths(
        ProcessStartInfo startInfo,
        string runDirectory,
        string userRoot,
        IEnumerable<string>? extraPaths)
    {
        var paths = new List<string>();

        if (extraPaths is not null)
        {
            foreach (var entry in extraPaths)
            {
                paths.AddRange(SplitPaths(entry));
            }
        }

        // 用户根目录优先于运行目录：把自建模块放在“工作目录”里就能直接 import。
        paths.Add(userRoot);
        paths.Add(runDirectory);

        // 当前进程可能已经设置过 PYTHONPATH，保留原有内容。
        var existing = startInfo.Environment.TryGetValue("PYTHONPATH", out var inherited) && !string.IsNullOrWhiteSpace(inherited)
            ? inherited
            : Environment.GetEnvironmentVariable("PYTHONPATH");

        if (!string.IsNullOrWhiteSpace(existing))
        {
            paths.AddRange(existing!.Split(
                new[] { ';' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        var combined = string.Join(';', paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().Trim('"'))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase));

        startInfo.Environment["PYTHONPATH"] = combined;
        startInfo.Environment["VISIONFLOW_PYTHON_PATHS"] = combined;
    }

    private static object? ToJsonValue(object? value)
    {
        if (value is null) return null;
        if (value is string or bool) return value;
        if (value is IImagePayload) return "<image>";
        if (value is Mat) return "<image>";
        if (value is IConvertible convertible)
        {
            try
            {
                return convertible.ToDouble(CultureInfo.InvariantCulture);
            }
            catch
            {
                // 非数值类型按文本传递。
            }
        }

        return value.ToString();
    }

    private static Mat? TryLoadImage(string text)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            if (File.Exists(text))
            {
                var mat = Cv2.ImRead(text, ImreadModes.Color);
                return mat.Empty() ? null : mat;
            }

            var cleaned = text.Trim();
            if (cleaned.StartsWith("data:image", StringComparison.OrdinalIgnoreCase))
            {
                var comma = cleaned.IndexOf(',');
                if (comma >= 0) cleaned = cleaned[(comma + 1)..];
            }

            if (cleaned.Length < 64) return null;

            var bytes = Convert.FromBase64String(cleaned);
            var decoded = Cv2.ImDecode(bytes, ImreadModes.Color);
            return decoded.Empty() ? null : decoded;
        }
        catch
        {
            return null;
        }
    }

    private static string Sanitize(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (text ?? "image").Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }
}
