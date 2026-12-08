using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using VisionFlow.Core.Scripting;

namespace VisionFlow.Algorithms.Scripting;

public sealed class ScriptDiagnostic
{
    public bool IsError { get; init; }

    public string Id { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    /// <summary>用户脚本中的行号（已扣除外层包装行）。0 表示无法定位。</summary>
    public int Line { get; init; }

    public override string ToString()
        => Line > 0 ? $"第 {Line} 行{(IsError ? "" : "（警告）")}：{Message}" : $"{(IsError ? "" : "（警告）")}{Message}";
}

public sealed class ScriptCompileResult
{
    public bool Success { get; init; }

    public string? Error { get; init; }

    public IReadOnlyList<ScriptDiagnostic> Diagnostics { get; init; } = Array.Empty<ScriptDiagnostic>();

    public Func<ScriptContext, object?>? Runner { get; init; }
}

internal sealed record ScriptCompilation(
    CSharpCompilation Compilation,
    SyntaxTree Tree,
    List<ScriptDiagnostic> Diagnostics,
    int BodyOffset,
    int FirstUserCodeLine,
    IReadOnlyList<string> ReferenceDirectories);

/// <summary>
/// 使用 SDK 自带的 Roslyn 在内存中编译用户 C# 脚本，并把编译结果缓存起来。
/// 脚本入口固定为：public static object? Run(ScriptContext ctx)。
/// </summary>
public static class ScriptCompiler
{
    private const int HeaderLineCount = 12;

    internal const string Header = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using OpenCvSharp;
using VisionFlow.Core.Scripting;

public static class UserScript
{
    public static object? Run(ScriptContext ctx)
    {
""";

    private const string Footer = """
    }
}
""";

    /// <summary>
    /// 用户脚本开头的 using 指令。用户代码整体运行在 Run() 方法体内，
    /// 如果原样保留，“using 命名空间;”会被当成方法内的 using 语句而编译失败
    /// （CS0118 / CS1001 / CS0210），所以统一提到文件级。
    /// </summary>
    private static readonly Regex UsingDirectiveRegex = new(
        @"^\s*(?<directive>(?:global\s+)?using\s+(?!var\s)(?!\()(?<body>.+?);\s*(?://.*)?)$",
        RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, ScriptCompileResult> Cache = new(StringComparer.Ordinal);
    private static readonly Lazy<IReadOnlyList<MetadataReference>> BaseReferences = new(LoadBaseReferences);

    /// <summary>
    /// 默认 DLL 目录：%AppData%\VisionFlow\cs-script\libs。
    /// 放进这里的 DLL 会被自动引用，也用于解析只写了文件名的引用。
    /// </summary>
    public static string DefaultReferenceDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VisionFlow",
        "cs-script",
        "libs");

    /// <summary>把节点参数里的引用目录解析为实际目录；留空时使用 <see cref="DefaultReferenceDirectory"/>。</summary>
    public static string ResolveReferenceDirectory(string? configured)
        => string.IsNullOrWhiteSpace(configured)
            ? DefaultReferenceDirectory
            : configured.Trim().Trim('"');

    /// <summary>确保默认 DLL 目录存在，返回目录路径。</summary>
    public static string EnsureReferenceDirectory()
    {
        try
        {
            Directory.CreateDirectory(DefaultReferenceDirectory);
        }
        catch
        {
            // 目录创建失败不阻断；引用解析阶段会给出文件不存在的提示。
        }

        return DefaultReferenceDirectory;
    }

    public static ScriptCompileResult Compile(string code, string references)
    {
        code ??= string.Empty;
        var referenceText = references ?? string.Empty;
        var key = Hash(code + "|" + referenceText);

        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var compiled = CompileCore(code, referenceText, key);
        if (compiled.Success)
        {
            Cache[key] = compiled;
        }

        return compiled;
    }

    public static string DefaultScript { get; } = """
// 可用变量：ctx.Inputs / ctx.Outputs / ctx.LogInfo(...)
// 读取上游：var value = ctx.GetInput("Value");  返回 dynamic，可直接访问属性，例如 value.X
// 需要强类型时：var image = ctx.GetInput<OpenCvSharp.Mat>("Image");
// 写入下游：ctx.SetOutput("Value", 123);
//
// 引用第三方 DLL：
//   1) 直接写路径：using HslCommunication.Profinet.Siemens;
//   2) 或把 dll 放进默认目录（编辑器里有“打开目录”按钮），脚本里直接 using 即可，无需填写引用。
var value = ctx.GetInput("Value");
ctx.LogInfo($"收到上游数据：{value ?? "<null>"}");
ctx.SetOutput("Text", "脚本执行完成");
return value;
""";

    /// <summary>构建补全/编译共用的 Roslyn 编译对象（入口包装与引用集合保持一致）。</summary>
    internal static ScriptCompilation BuildCompilation(string code, string references)
    {
        var diagnostics = new List<ScriptDiagnostic>();
        var referencePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referenceDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var reference in BaseReferences.Value)
        {
            if (reference.Display is { Length: > 0 } path)
            {
                referencePaths.Add(path);
            }
        }

        AddUserReferences(references ?? string.Empty, referencePaths, referenceDirectories, diagnostics);

        var metadataReferences = referencePaths
            .Where(File.Exists)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToList();

        // 用户写在脚本开头的 using 必须放在类声明之前，方法体内只保留其余语句；
        // 被提升的行原地替换为空格，保证行号与光标偏移不变。
        var (prefix, body, prefixLineCount) = HoistUsings(code ?? string.Empty);

        var source = prefix.Length == 0
            ? Header + body + "\n" + Footer
            : prefix + Header + body + "\n" + Footer;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);

        var options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Debug,
            allowUnsafe: true,
            nullableContextOptions: NullableContextOptions.Enable);

        var compilation = CSharpCompilation.Create(
            "VisionFlow.Script.Completion",
            new[] { syntaxTree },
            metadataReferences,
            options);

        return new ScriptCompilation(
            compilation,
            syntaxTree,
            diagnostics,
            prefix.Length + Header.Length,
            HeaderLineCount + prefixLineCount,
            referenceDirectories.ToList());
    }

    private static ScriptCompileResult CompileCore(string code, string references, string hash)
    {
        try
        {
            var compilation = BuildCompilation(code, references);
            var diagnostics = new List<ScriptDiagnostic>(compilation.Diagnostics);

            using var stream = new MemoryStream();
            var emit = compilation.Compilation.Emit(stream);

            foreach (var diagnostic in compilation.Compilation.GetDiagnostics())
            {
                if (diagnostic.Severity < DiagnosticSeverity.Warning)
                {
                    continue;
                }

                diagnostics.Add(ToDiagnostic(diagnostic, compilation.FirstUserCodeLine));
            }

            foreach (var diagnostic in emit.Diagnostics)
            {
                if (diagnostic.Severity < DiagnosticSeverity.Warning)
                {
                    continue;
                }

                if (diagnostics.Any(d => d.Id == diagnostic.Id && d.Message == diagnostic.GetMessage()))
                {
                    continue;
                }

                diagnostics.Add(ToDiagnostic(diagnostic, compilation.FirstUserCodeLine));
            }

            if (!emit.Success)
            {
                var errors = diagnostics.Where(d => d.IsError).ToList();
                return new ScriptCompileResult
                {
                    Success = false,
                    Error = errors.Count == 0 ? "脚本编译失败。" : string.Join("\n", errors.Take(8)),
                    Diagnostics = diagnostics
                };
            }

            stream.Position = 0;
            var context = new ScriptAssemblyLoadContext(
                "VisionFlow.Script." + hash[..16],
                compilation.ReferenceDirectories);
            var assembly = context.LoadFromStream(stream);
            var type = assembly.GetType("UserScript")
                       ?? assembly.GetTypes().FirstOrDefault(t => t.Name == "UserScript");

            var method = type?.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
            if (method is null)
            {
                return new ScriptCompileResult
                {
                    Success = false,
                    Error = "脚本入口方法 Run(ScriptContext ctx) 不存在。",
                    Diagnostics = diagnostics
                };
            }

            var runner = (Func<ScriptContext, object?>)Delegate.CreateDelegate(
                typeof(Func<ScriptContext, object?>),
                method);

            return new ScriptCompileResult
            {
                Success = true,
                Diagnostics = diagnostics,
                Runner = runner
            };
        }
        catch (Exception ex)
        {
            return new ScriptCompileResult
            {
                Success = false,
                Error = $"脚本编译异常：{ex.Message}",
                Diagnostics = new[]
                {
                    new ScriptDiagnostic { IsError = true, Message = ex.Message }
                }
            };
        }
    }

    private static ScriptDiagnostic ToDiagnostic(Diagnostic diagnostic, int firstUserCodeLine)
    {
        var line = diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1;
        return new ScriptDiagnostic
        {
            IsError = diagnostic.Severity == DiagnosticSeverity.Error,
            Id = diagnostic.Id,
            Message = diagnostic.GetMessage(),
            Line = line > firstUserCodeLine ? line - firstUserCodeLine : 0
        };
    }

    /// <summary>把脚本开头的 using 指令提到文件级；正文中对应行替换为空格以保持行号/偏移不变。</summary>
    private static (string Prefix, string Body, int PrefixLineCount) HoistUsings(string code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return (string.Empty, code ?? string.Empty, 0);
        }

        var masked = new StringBuilder(code);
        var prefix = new StringBuilder();
        var prefixLines = 0;
        var index = 0;
        var inHead = true;

        while (inHead && index < code.Length)
        {
            var lineEnd = code.IndexOf('\n', index);
            var isLastLine = lineEnd < 0;
            if (isLastLine)
            {
                lineEnd = code.Length;
            }

            var contentEnd = lineEnd > index && code[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
            var line = code[index..contentEnd];
            var trimmed = line.Trim();

            if (trimmed.Length == 0
                || trimmed.StartsWith("//", StringComparison.Ordinal)
                || trimmed.StartsWith("/*", StringComparison.Ordinal))
            {
                // 空行与注释不打断文件头，继续寻找 using。
            }
            else if (UsingDirectiveRegex.IsMatch(line))
            {
                prefix.Append(trimmed).Append('\n');
                prefixLines++;

                for (var i = index; i < contentEnd; i++)
                {
                    masked[i] = ' ';
                }
            }
            else
            {
                inHead = false;
            }

            index = isLastLine ? code.Length : lineEnd + 1;
        }

        return (prefix.ToString(), masked.ToString(), prefixLines);
    }

    private static void AddUserReferences(
        string references,
        HashSet<string> paths,
        HashSet<string> directories,
        List<ScriptDiagnostic> diagnostics)
    {
        var defaultDirectory = DefaultReferenceDirectory;

        // 默认目录里的 DLL 自动参与编译，用户把包丢进去就能直接 using。
        if (Directory.Exists(defaultDirectory))
        {
            try
            {
                foreach (var dll in Directory.EnumerateFiles(defaultDirectory, "*.dll", SearchOption.TopDirectoryOnly))
                {
                    paths.Add(Path.GetFullPath(dll));
                }

                directories.Add(defaultDirectory);
            }
            catch (Exception ex)
            {
                diagnostics.Add(new ScriptDiagnostic
                {
                    IsError = false,
                    Message = $"无法枚举默认引用目录“{defaultDirectory}”：{ex.Message}"
                });
            }
        }

        if (string.IsNullOrWhiteSpace(references))
        {
            return;
        }

        var items = references.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in items)
        {
            var item = raw.Trim().Trim('"');
            if (item.Length == 0 || item.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            // 目录引用：加载目录下的全部 DLL，方便一次性引入整套第三方库。
            var directory = ResolveDirectory(item, defaultDirectory);
            if (directory is not null)
            {
                try
                {
                    foreach (var dll in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
                    {
                        paths.Add(Path.GetFullPath(dll));
                    }

                    directories.Add(directory);
                }
                catch (Exception ex)
                {
                    diagnostics.Add(new ScriptDiagnostic
                    {
                        IsError = false,
                        Message = $"无法枚举引用目录“{directory}”：{ex.Message}"
                    });
                }

                continue;
            }

            if (item.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                var fullPath = ResolveFile(item, defaultDirectory);
                if (fullPath is not null)
                {
                    paths.Add(fullPath);
                    directories.Add(Path.GetDirectoryName(fullPath)!);
                }
                else
                {
                    diagnostics.Add(new ScriptDiagnostic
                    {
                        IsError = false,
                        Message = $"引用文件不存在：{item}（已查找当前目录与“{defaultDirectory}”）"
                    });
                }

                continue;
            }

            // 程序集名称：先尝试已加载程序集，再尝试默认目录下的同名 dll。
            try
            {
                var location = Assembly.Load(new AssemblyName(item)).Location;
                if (!string.IsNullOrWhiteSpace(location))
                {
                    paths.Add(location);
                    directories.Add(Path.GetDirectoryName(location)!);
                    continue;
                }
            }
            catch
            {
                // 交给默认目录兜底。
            }

            var named = ResolveFile(item + ".dll", defaultDirectory);
            if (named is not null)
            {
                paths.Add(named);
                directories.Add(Path.GetDirectoryName(named)!);
                continue;
            }

            diagnostics.Add(new ScriptDiagnostic
            {
                IsError = false,
                Message = $"无法加载引用“{item}”：既不是已加载程序集，也不在“{defaultDirectory}”中。"
            });
        }
    }

    private static string? ResolveDirectory(string item, string defaultDirectory)
    {
        if (Directory.Exists(item))
        {
            return Path.GetFullPath(item);
        }

        if (Path.IsPathRooted(item))
        {
            return null;
        }

        var candidate = Path.GetFullPath(Path.Combine(defaultDirectory, item));
        return Directory.Exists(candidate) ? candidate : null;
    }

    private static string? ResolveFile(string item, string defaultDirectory)
    {
        if (File.Exists(item))
        {
            return Path.GetFullPath(item);
        }

        if (Path.IsPathRooted(item))
        {
            return null;
        }

        var local = Path.GetFullPath(item);
        if (File.Exists(local))
        {
            return local;
        }

        var inDefault = Path.GetFullPath(Path.Combine(defaultDirectory, item));
        return File.Exists(inDefault) ? inDefault : null;
    }

    private static IReadOnlyList<MetadataReference> LoadBaseReferences()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (!string.IsNullOrWhiteSpace(trusted))
        {
            foreach (var path in trusted.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (File.Exists(path))
                {
                    paths.Add(path);
                }
            }
        }

        AddAssembly(paths, typeof(ScriptContext).Assembly);
        AddAssembly(paths, typeof(OpenCvSharp.Mat).Assembly);
        AddAssembly(paths, typeof(ScriptCompiler).Assembly);

        // GetInput 返回 dynamic，成员访问需要 Microsoft.CSharp 里的运行时绑定器。
        try
        {
            var microsoftCSharp = Assembly.Load("Microsoft.CSharp");
            AddAssembly(paths, microsoftCSharp);
        }
        catch
        {
            // 某些裁剪发布不包含 Microsoft.CSharp，dynamic 会退化为编译错误，这里忽略。
        }

        return paths
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToList();
    }

    private static void AddAssembly(HashSet<string> paths, Assembly assembly)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(assembly.Location) && File.Exists(assembly.Location))
            {
                paths.Add(assembly.Location);
            }
        }
        catch
        {
            // 单文件发布等场景没有物理位置，忽略。
        }
    }

    private static string Hash(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes);
    }

    /// <summary>
    /// 脚本程序集在独立可回收上下文中加载；第三方依赖按引用目录建索引，
    /// 避免运行时只找到编译期引用、却加载不到 DLL 所在目录的依赖。
    /// </summary>
    private sealed class ScriptAssemblyLoadContext : AssemblyLoadContext
    {
        private readonly Dictionary<string, string> _probe;

        public ScriptAssemblyLoadContext(string name, IEnumerable<string> directories)
            : base(name, isCollectible: true)
        {
            _probe = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                try
                {
                    foreach (var dll in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
                    {
                        _probe.TryAdd(Path.GetFileNameWithoutExtension(dll), dll);
                    }
                }
                catch
                {
                    // 目录不可读时跳过，依赖仍可由默认上下文解析。
                }
            }
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name is not null && _probe.TryGetValue(assemblyName.Name, out var path))
            {
                try
                {
                    return LoadFromAssemblyPath(path);
                }
                catch
                {
                    return null;
                }
            }

            return null;
        }
    }
}