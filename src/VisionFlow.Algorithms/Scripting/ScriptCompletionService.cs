using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Scripting;

public sealed class ScriptCompletionItem
{
    public string DisplayText { get; init; } = string.Empty;

    public string InsertText { get; init; } = string.Empty;

    public string Kind { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    /// <summary>在当前脚本中的替换起点（0 基）。</summary>
    public int ReplaceStart { get; init; }

    /// <summary>需要替换的前缀长度。</summary>
    public int ReplaceLength { get; init; }

    public int SortOrder { get; init; }

    public override string ToString() => DisplayText;
}

/// <summary>
/// 基于 Roslyn 语义模型的轻量补全：输入“.”后列出成员，Ctrl+Space 列出当前作用域内的变量、
/// 方法和类型。不依赖 Microsoft.CodeAnalysis.Features 包。
/// </summary>
public static class ScriptCompletionService
{
    private static readonly string[] Keywords =
    {
        "if", "else", "for", "foreach", "while", "do", "switch", "case", "break", "continue",
        "return", "var", "new", "true", "false", "null", "using", "try", "catch", "finally",
        "throw", "static", "public", "private", "class", "void", "double", "float", "int",
        "string", "bool", "object", "async", "await", "string.Join"
    };

    private static readonly Regex GetInputPattern = new(
        "ctx\\s*\\.\\s*GetInput\\s*\\(\\s*\"(?<port>[^\"]+)\"\\s*\\)",
        RegexOptions.Compiled);

    public static IReadOnlyList<ScriptCompletionItem> GetCompletions(
        string code,
        int caretOffset,
        string references,
        IReadOnlyDictionary<string, object?>? inputs = null)
    {
        code ??= string.Empty;
        caretOffset = Math.Clamp(caretOffset, 0, code.Length);

        // 把上游缓存输入的真实类型注入为 GetInput<T>，让 Roslyn 能推断
        // “var value = ctx.GetInput("Value"); value.” 里 value 的具体类型。
        var prepared = PrepareCompilationCode(code, inputs, out var shifts);
        var script = ScriptCompiler.BuildCompilation(prepared, references);
        var model = script.Compilation.GetSemanticModel(script.Tree);
        var root = script.Tree.GetRoot();

        var wrappedCaret = script.BodyOffset + Adjust(caretOffset, shifts);

        // 找出光标前的标识符前缀。
        var prefixStart = caretOffset;
        while (prefixStart > 0 && IsIdentifierChar(code[prefixStart - 1]))
        {
            prefixStart--;
        }

        var prefix = code[prefixStart..caretOffset];
        var isMemberAccess = prefixStart > 0 && code[prefixStart - 1] == '.';

        List<ISymbol> symbols;

        if (isMemberAccess)
        {
            // 语法节点位置是“包装后的绝对偏移”，需要把用户代码偏移加上脚本头部长度。
            var container = ResolveMemberContainer(root, model, script.BodyOffset + Adjust(prefixStart, shifts));
            symbols = container is null
                ? new List<ISymbol>()
                : model.LookupSymbols(wrappedCaret, container)
                    .Where(s => s.Kind != SymbolKind.NamedType || s is INamedTypeSymbol)
                    .ToList();

            // Roslyn 在某些情况下拿不到容器类型（例如引用了尚未加载的程序集），
            // 这里为脚本里最常用的对象提供一份兜底成员表，保证按“.”一定有提示。
            var owner = ReadIdentifierBefore(code, prefixStart - 1);
            var items = BuildItems(symbols, prefix, prefixStart, prefix.Length);
            if (items.Count == 0)
            {
                items = FallbackMembers(owner, prefix, prefixStart, prefix.Length);
            }

            if (items.Count == 0)
            {
                // 最后用运行时的真实对象反射出成员：var value = ctx.GetInput("Value"); value.
                items = RuntimeMembers(ResolveOwnerValue(owner, code, prefixStart, inputs), prefix, prefixStart, prefix.Length);
            }

            return items
                .OrderBy(i => i.SortOrder)
                .ThenBy(i => i.DisplayText, StringComparer.OrdinalIgnoreCase)
                .Take(300)
                .ToList();
        }
        else
        {
            symbols = model.LookupSymbols(wrappedCaret).ToList();

            // Roslyn 的 LookupSymbols 不返回关键字，这里补充常用关键字。
            var keywordItems = Keywords
                .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(k => new ScriptCompletionItem
                {
                    DisplayText = k,
                    InsertText = k,
                    Kind = "关键字",
                    Description = "C# 关键字",
                    ReplaceStart = prefixStart,
                    ReplaceLength = prefix.Length,
                    SortOrder = 90
                })
                .ToList();

            var symbolItems = BuildItems(symbols, prefix, prefixStart, prefix.Length);
            return keywordItems.Concat(symbolItems)
                .GroupBy(i => i.DisplayText, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(i => i.SortOrder)
                .ThenBy(i => i.DisplayText, StringComparer.OrdinalIgnoreCase)
                .Take(300)
                .ToList();
        }

        return BuildItems(symbols, prefix, prefixStart, prefix.Length)
            .OrderBy(i => i.SortOrder)
            .ThenBy(i => i.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Take(300)
            .ToList();
    }

    /// <summary>把光标处的成员访问表达式解析成容器类型。</summary>
    private static INamespaceOrTypeSymbol? ResolveMemberContainer(SyntaxNode root, SemanticModel model, int prefixStart)
    {
        var dotPosition = prefixStart - 1;
        var token = root.FindToken(Math.Max(0, dotPosition - 1));
        SyntaxNode? node = token.Parent;

        MemberAccessExpressionSyntax? access = null;
        while (node is not null)
        {
            if (node is MemberAccessExpressionSyntax candidate)
            {
                // “text.” 这种未输入成员名的情况，Roslyn 会把缺失标识符排在换行之后，
                // 位置可能落到光标右侧，因此缺失名称时不再用 Span 做上界判断。
                if (candidate.OperatorToken.SpanStart <= dotPosition
                    && (candidate.Name.IsMissing || candidate.Name.Span.End <= prefixStart))
                {
                    access = candidate;
                    if (candidate.OperatorToken.SpanStart == dotPosition)
                    {
                        break;
                    }
                }
            }

            node = node.Parent;
        }

        if (access is null)
        {
            return null;
        }

        var expression = access.Expression;
        var typeInfo = model.GetTypeInfo(expression);
        var type = typeInfo.Type ?? typeInfo.ConvertedType;

        if (type is null)
        {
            type = model.GetSymbolInfo(expression).Symbol switch
            {
                INamedTypeSymbol named => named,
                ILocalSymbol local => local.Type,
                IParameterSymbol parameter => parameter.Type,
                IFieldSymbol field => field.Type,
                IPropertySymbol property => property.Type,
                _ => null
            };
        }

        return type as INamespaceOrTypeSymbol;
    }

    private static List<ScriptCompletionItem> BuildItems(
        IReadOnlyList<ISymbol> symbols,
        string prefix,
        int replaceStart,
        int replaceLength)
    {
        var items = new List<ScriptCompletionItem>();

        foreach (var symbol in symbols)
        {
            var name = symbol.Name;
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith("<", StringComparison.Ordinal)) continue;
            if (name == ".ctor" || name == "Finalize") continue;
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

            var (kind, sort, description) = Describe(symbol);

            items.Add(new ScriptCompletionItem
            {
                DisplayText = symbol is IMethodSymbol method ? $"{name}({DescribeParameters(method)})" : name,
                InsertText = name,
                Kind = kind,
                Description = description,
                ReplaceStart = replaceStart,
                ReplaceLength = replaceLength,
                SortOrder = sort
            });
        }

        return items
            .GroupBy(i => i.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private static (string Kind, int Sort, string Description) Describe(ISymbol symbol)
        => symbol switch
        {
            ILocalSymbol local => ("局部变量", 0, $"{local.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {local.Name}"),
            IParameterSymbol parameter => ("参数", 1, $"{parameter.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {parameter.Name}"),
            IFieldSymbol field => ("字段", 10, $"{(field.IsStatic ? "static " : "")}{field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {field.Name}"),
            IPropertySymbol property => ("属性", 20, $"{property.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {property.Name}"),
            IMethodSymbol method => ("方法", 30, $"{method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {method.Name}({DescribeParameters(method)})"),
            IEventSymbol @event => ("事件", 40, @event.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)),
            INamedTypeSymbol type => ("类型", 60, type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)),
            INamespaceSymbol ns => ("命名空间", 70, ns.ToDisplayString()),
            _ => ("成员", 50, symbol.ToDisplayString())
        };

    private static string DescribeParameters(IMethodSymbol method)
        => string.Join(", ", method.Parameters.Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) + " " + p.Name));

    private static bool IsIdentifierChar(char c)
        => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>读取点号之前的标识符（例如 “ctx.” 返回 “ctx”）。</summary>
    private static string ReadIdentifierBefore(string text, int dotIndex)
    {
        if (string.IsNullOrEmpty(text) || dotIndex <= 0 || dotIndex > text.Length)
        {
            return string.Empty;
        }

        var end = Math.Min(dotIndex, text.Length);
        var start = end;
        while (start > 0 && IsIdentifierChar(text[start - 1]))
        {
            start--;
        }

        return start < end ? text[start..end] : string.Empty;
    }

    /// <summary>把已知运行期类型的 ctx.GetInput("Port") 改写成泛型调用，供 Roslyn 推断变量类型。</summary>
    private static string PrepareCompilationCode(
        string code,
        IReadOnlyDictionary<string, object?>? inputs,
        out List<(int End, int Delta)> shifts)
    {
        shifts = new List<(int End, int Delta)>();
        if (inputs is null || inputs.Count == 0) return code;

        var matches = GetInputPattern.Matches(code);
        if (matches.Count == 0) return code;

        var builder = new StringBuilder(code.Length + matches.Count * 24);
        var last = 0;

        foreach (Match match in matches)
        {
            var port = match.Groups["port"].Value;
            if (!inputs.TryGetValue(port, out var value)) continue;

            var typeName = ResolveRuntimeTypeName(value);
            if (string.IsNullOrWhiteSpace(typeName)) continue;

            builder.Append(code, last, match.Index - last);
            var replacement = $"ctx.GetInput<{typeName}>(\"{port}\")";
            builder.Append(replacement);
            shifts.Add((match.Index + match.Length, replacement.Length - match.Length));
            last = match.Index + match.Length;
        }

        if (last == 0) return code;

        builder.Append(code, last, code.Length - last);
        return builder.ToString();
    }

    private static int Adjust(int position, List<(int End, int Delta)> shifts)
    {
        var total = 0;
        foreach (var (end, delta) in shifts)
        {
            if (end <= position)
            {
                total += delta;
            }
        }

        return position + total;
    }

    private static string? ResolveRuntimeTypeName(object? value) => value switch
    {
        null => null,
        string => "string",
        bool => "bool",
        int => "int",
        long => "long",
        short => "short",
        byte => "byte",
        sbyte => "sbyte",
        uint => "uint",
        ulong => "ulong",
        ushort => "ushort",
        double => "double",
        float => "float",
        decimal => "decimal",
        char => "char",
        PointData => "VisionFlow.Core.Models.PointData",
        NodeData => value.GetType().FullName,
        IImagePayload => value.GetType().FullName,
        OpenCvSharp.Mat => "OpenCvSharp.Mat",
        _ => value.GetType().FullName
    };

    /// <summary>根据“变量 = ctx.GetInput("端口")”或“ctx.GetInput("端口").”找到运行期对象。</summary>
    private static object? ResolveOwnerValue(
        string owner,
        string code,
        int prefixStart,
        IReadOnlyDictionary<string, object?>? inputs)
    {
        if (inputs is null || inputs.Count == 0) return null;

        var head = code[..Math.Clamp(prefixStart, 0, code.Length)];

        if (!string.IsNullOrEmpty(owner))
        {
            var pattern = "\\b" + Regex.Escape(owner)
                          + "\\s*=\\s*ctx\\s*\\.\\s*GetInput\\s*\\(\\s*\"(?<port>[^\"]+)\"\\s*\\)";
            var match = Regex.Matches(head, pattern).Cast<Match>().LastOrDefault();
            if (match is not null && inputs.TryGetValue(match.Groups["port"].Value, out var value))
            {
                return value;
            }
        }

        var tail = code[..Math.Max(0, prefixStart - 1)];
        var inline = Regex.Match(tail, "ctx\\s*\\.\\s*GetInput\\s*\\(\\s*\"(?<port>[^\"]+)\"\\s*\\)\\s*$");
        if (inline.Success && inputs.TryGetValue(inline.Groups["port"].Value, out var inlineValue))
        {
            return inlineValue;
        }

        return null;
    }

    private static List<ScriptCompletionItem> RuntimeMembers(
        object? value,
        string prefix,
        int replaceStart,
        int replaceLength)
    {
        if (value is null) return new List<ScriptCompletionItem>();

        var type = value.GetType();
        var items = new List<ScriptCompletionItem>();

        void Add(string name, string kind, string description, int sort)
        {
            if (string.IsNullOrWhiteSpace(name) || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            items.Add(new ScriptCompletionItem
            {
                DisplayText = name,
                InsertText = name,
                Kind = kind,
                Description = description,
                ReplaceStart = replaceStart,
                ReplaceLength = replaceLength,
                SortOrder = sort
            });
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
            Add(property.Name, "属性", $"{FriendlyTypeName(property.PropertyType)} {property.Name}", 20);
        }

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            Add(field.Name, "字段", $"{FriendlyTypeName(field.FieldType)} {field.Name}", 10);
        }

        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || method.Name.StartsWith("get_", StringComparison.Ordinal)) continue;
            if (method.DeclaringType == typeof(object)
                && method.Name is not ("ToString" or "Equals" or "GetHashCode"))
            {
                continue;
            }

            var signature = $"{method.Name}({string.Join(", ", method.GetParameters().Select(p => FriendlyTypeName(p.ParameterType)))})";
            Add(signature, "方法", description: $"{FriendlyTypeName(method.ReturnType)} {signature}", 30);
        }

        return items
            .GroupBy(i => i.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private static string FriendlyTypeName(Type type)
    {
        if (!type.IsGenericType) return type.Name;
        var name = type.Name;
        var tick = name.IndexOf('`');
        if (tick >= 0) name = name[..tick];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(FriendlyTypeName))}>";
    }

    /// <summary>
    /// Roslyn 解析不到容器类型时的兜底成员表（脚本里最常用的对象），
    /// 保证按下“.”一定有可选项。
    /// </summary>
    private static List<ScriptCompletionItem> FallbackMembers(
        string owner,
        string prefix,
        int replaceStart,
        int replaceLength)
    {
        owner ??= string.Empty;

        var members = owner switch
        {
            "ctx" or "context" or "scriptContext" => ScriptContextMembers,
            "Math" or "System.Math" => MathMembers,
            "Mat" or "OpenCvSharp.Mat" => MatMembers,
            "string" or "String" => StringMembers,
            "Console" => ConsoleMembers,
            "Convert" => ConvertMembers,
            "double" or "float" or "int" or "byte" => NumericMembers,
            _ => Array.Empty<MemberEntry>()
        };

        var items = new List<ScriptCompletionItem>();
        foreach (var member in members)
        {
            if (!member.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            items.Add(new ScriptCompletionItem
            {
                DisplayText = member.Signature ?? member.Name,
                InsertText = member.Name,
                Kind = member.Method ? "方法" : "属性",
                Description = member.Description,
                ReplaceStart = replaceStart,
                ReplaceLength = replaceLength,
                SortOrder = member.Method ? 30 : 20
            });
        }

        return items
            .GroupBy(i => i.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private readonly record struct MemberEntry(
        string Name,
        string? Signature,
        string Description,
        bool Method = false);

    private static readonly MemberEntry[] ScriptContextMembers =
    {
        new("Inputs", null, "上游输入字典 IReadOnlyDictionary<string, object?>"),
        new("Outputs", null, "下游输出字典 Dictionary<string, object?>"),
        new("Metrics", null, "运行指标字典 Dictionary<string, double>"),
        new("CancellationToken", null, "运行取消令牌 CancellationToken"),
        new("Logs", null, "日志列表 IReadOnlyList<string>"),
        new("GetInput", "GetInput(string port)", "读取上游输入（返回 dynamic，可直接访问属性）", true),
        new("GetInput", "GetInput<T>(string port)", "读取上游输入并转换为类型 T", true),
        new("SetOutput", "SetOutput(string port, object? value)", "写入下游输出（按端口名）", true),
        new("SetMetric", "SetMetric(string name, double value)", "记录运行指标", true),
        new("LogInfo", "LogInfo(string message)", "记录 INFO 日志", true),
        new("LogWarn", "LogWarn(string message)", "记录 WARN 日志", true),
        new("LogError", "LogError(string message)", "记录 ERROR 日志", true),
        new("ThrowIfCancellationRequested", "ThrowIfCancellationRequested()", "检查运行是否已取消", true)
    };

    private static readonly MemberEntry[] MathMembers =
    {
        new("Abs", "Abs(value)", "绝对值", true),
        new("Sqrt", "Sqrt(value)", "平方根", true),
        new("Pow", "Pow(x, y)", "幂运算", true),
        new("Round", "Round(value)", "四舍五入", true),
        new("Floor", "Floor(value)", "向下取整", true),
        new("Ceiling", "Ceiling(value)", "向上取整", true),
        new("Truncate", "Truncate(value)", "截断小数部分", true),
        new("Log", "Log(value)", "自然对数", true),
        new("Log10", "Log10(value)", "以 10 为底的对数", true),
        new("Exp", "Exp(value)", "自然指数", true),
        new("Sin", "Sin(radians)", "正弦", true),
        new("Cos", "Cos(radians)", "余弦", true),
        new("Tan", "Tan(radians)", "正切", true),
        new("Atan2", "Atan2(y, x)", "反正切（两参数）", true),
        new("Min", "Min(a, b)", "最小值", true),
        new("Max", "Max(a, b)", "最大值", true),
        new("Clamp", "Clamp(value, min, max)", "把值限制在区间内", true),
        new("PI", null, "圆周率常量"),
        new("E", null, "自然常数常量")
    };

    private static readonly MemberEntry[] MatMembers =
    {
        new("Width", null, "图像宽度"),
        new("Height", null, "图像高度"),
        new("Rows", null, "行数"),
        new("Cols", null, "列数"),
        new("Channels", null, "通道数"),
        new("Depth", null, "像素位深"),
        new("Type", null, "Mat 类型"),
        new("Empty", "Empty()", "是否为空图像", true),
        new("Clone", "Clone()", "深拷贝一张图像", true),
        new("CopyTo", "CopyTo(destination)", "复制到目标图像", true),
        new("ConvertTo", "ConvertTo(destination, type)", "转换类型", true),
        new("CvtColor", "CvtColor(target, code)", "颜色空间转换", true),
        new("Resize", "Resize(target, size)", "缩放图像", true),
        new("Get", "Get<T>(row, col)", "读取像素", true),
        new("Set", "Set(row, col, value)", "写入像素", true),
        new("At", "At<T>(row, col)", "访问像素", true)
    };

    private static readonly MemberEntry[] StringMembers =
    {
        new("Length", null, "字符串长度"),
        new("Trim", "Trim()", "去掉首尾空白", true),
        new("Split", "Split(separator)", "按分隔符拆分", true),
        new("Replace", "Replace(oldValue, newValue)", "替换子串", true),
        new("Substring", "Substring(startIndex)", "截取子串", true),
        new("Contains", "Contains(value)", "是否包含子串", true),
        new("StartsWith", "StartsWith(value)", "是否以指定内容开头", true),
        new("EndsWith", "EndsWith(value)", "是否以指定内容结尾", true),
        new("ToUpper", "ToUpper()", "转为大写", true),
        new("ToLower", "ToLower()", "转为小写", true),
        new("ToString", "ToString()", "转为字符串", true)
    };

    private static readonly MemberEntry[] ConsoleMembers =
    {
        new("WriteLine", "WriteLine(value)", "输出一行日志", true),
        new("Write", "Write(value)", "输出内容", true)
    };

    private static readonly MemberEntry[] ConvertMembers =
    {
        new("ToDouble", "ToDouble(value)", "转为 double", true),
        new("ToInt32", "ToInt32(value)", "转为 int", true),
        new("ToString", "ToString(value)", "转为 string", true)
    };

    private static readonly MemberEntry[] NumericMembers =
    {
        new("ToString", "ToString()", "转为字符串", true),
        new("Equals", "Equals(value)", "比较是否相等", true)
    };

    public static string GetQuickInfo(string code, int caretOffset, string references)
    {
        try
        {
            code ??= string.Empty;
            caretOffset = Math.Clamp(caretOffset, 0, code.Length);

            var script = ScriptCompiler.BuildCompilation(code, references);
            var model = script.Compilation.GetSemanticModel(script.Tree);
            var root = script.Tree.GetRoot();
            var position = script.BodyOffset + caretOffset;
            var token = root.FindToken(Math.Max(0, position - 1));

            if (token.Parent is null) return string.Empty;

            var symbol = model.GetSymbolInfo(token.Parent).Symbol
                         ?? model.GetDeclaredSymbol(token.Parent);

            if (symbol is null) return string.Empty;

            var builder = new StringBuilder();
            builder.Append(symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));

            if (symbol is IMethodSymbol method)
            {
                builder.Append("(").Append(DescribeParameters(method)).Append(")");
            }

            var documentation = symbol.GetDocumentationCommentXml();
            if (!string.IsNullOrWhiteSpace(documentation))
            {
                builder.AppendLine();
                builder.Append(documentation.Trim());
            }

            return builder.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }
}
