using System.Text;

namespace VisionFlow.Algorithms.Scripting;

/// <summary>代码着色使用的词法类别（与具体主题颜色无关，便于测试）。</summary>
public enum CodeTokenKind
{
    Plain,
    Keyword,
    Type,
    String,
    Comment,
    Number,
    Method,
    Variable,
    Preprocessor
}

/// <summary>一段带类别的源码区间，Start/Length 基于原始文本索引。</summary>
public readonly record struct CodeToken(int Start, int Length, CodeTokenKind Kind);

/// <summary>
/// C# 轻量词法分析：只做着色需要的分类（关键字/类型/方法/变量/字符串/注释/数字），
/// 不构建语法树，遇到无法识别的字符按普通文本处理。
/// </summary>
public static class CSharpCodeTokenizer
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while", "var", "async", "await", "yield", "record", "init", "when",
        "global", "partial", "dynamic", "nameof", "with", "required", "scoped", "file"
    };

    public static IReadOnlyList<CodeToken> Tokenize(string? text)
    {
        var source = text ?? string.Empty;
        var tokens = new List<CodeToken>();
        var i = 0;

        while (i < source.Length)
        {
            var ch = source[i];

            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            // 预处理器指令：位于行首（允许前导空白）的 # 直到行尾。
            if (ch == '#' && IsLineStart(source, i))
            {
                var end = LineEnd(source, i);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Preprocessor));
                i = end;
                continue;
            }

            // 单行 / 块注释。
            if (ch == '/' && i + 1 < source.Length)
            {
                if (source[i + 1] == '/')
                {
                    var end = LineEnd(source, i);
                    tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Comment));
                    i = end;
                    continue;
                }

                if (source[i + 1] == '*')
                {
                    var close = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    var end = close < 0 ? source.Length : close + 2;
                    tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Comment));
                    i = end;
                    continue;
                }
            }

            // 字符字面量。
            if (ch == '\'')
            {
                var end = ScanQuoted(source, i, '\'', allowNewline: false);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.String));
                i = end;
                continue;
            }

            // 字符串：普通 / 逐字 / 内插。
            if (ch == '"' || ((ch == '@' || ch == '$') && i + 1 < source.Length && source[i + 1] == '"'))
            {
                var quote = source.IndexOf('"', i);
                var verbatim = quote > i && source[i] == '@';
                var end = ScanCSharpString(source, i);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.String));
                i = end;
                continue;
            }

            if (char.IsDigit(ch) || (ch == '.' && i + 1 < source.Length && char.IsDigit(source[i + 1])))
            {
                var end = ScanNumber(source, i);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Number));
                i = end;
                continue;
            }

            if (IsIdentifierStart(ch))
            {
                var end = i + 1;
                while (end < source.Length && IsIdentifierPart(source[end]))
                {
                    end++;
                }

                var word = source.Substring(i, end - i);
                var kind = ClassifyIdentifier(source, end, word);
                tokens.Add(new CodeToken(i, word.Length, kind));
                i = end;
                continue;
            }

            i++;
        }

        return tokens;
    }

    private static CodeTokenKind ClassifyIdentifier(string source, int end, string word)
    {
        if (Keywords.Contains(word))
        {
            return CodeTokenKind.Keyword;
        }

        var next = NextNonSpace(source, end);
        if (next >= 0 && source[next] == '(')
        {
            return CodeTokenKind.Method;
        }

        if (next >= 0 && source[next] == '<')
        {
            // 泛型类型：List<int> / Dictionary<string, object>
            return CodeTokenKind.Type;
        }

        return char.IsUpper(word[0]) ? CodeTokenKind.Type : CodeTokenKind.Variable;
    }

    private static int NextNonSpace(string source, int index)
    {
        while (index < source.Length && char.IsWhiteSpace(source[index]))
        {
            index++;
        }

        return index < source.Length ? index : -1;
    }

    private static bool IsLineStart(string source, int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            if (source[i] == '\n' || source[i] == '\r')
            {
                return true;
            }

            if (!char.IsWhiteSpace(source[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static int LineEnd(string source, int index)
    {
        var end = source.IndexOfAny(new[] { '\r', '\n' }, index);
        return end < 0 ? source.Length : end;
    }

    private static int ScanCSharpString(string source, int start)
    {
        var i = start;
        var verbatim = false;

        while (i < source.Length && source[i] != '"')
        {
            if (source[i] == '@')
            {
                verbatim = true;
            }

            i++;
        }

        if (i >= source.Length)
        {
            return source.Length;
        }

        i++; // 跳过起始引号
        while (i < source.Length)
        {
            var ch = source[i];
            if (verbatim)
            {
                if (ch == '"')
                {
                    if (i + 1 < source.Length && source[i + 1] == '"')
                    {
                        i += 2;
                        continue;
                    }

                    return i + 1;
                }

                i++;
                continue;
            }

            if (ch == '\\')
            {
                i += 2;
                continue;
            }

            if (ch == '"' || ch == '\n' || ch == '\r')
            {
                return ch == '"' ? i + 1 : i;
            }

            i++;
        }

        return source.Length;
    }

    private static int ScanQuoted(string source, int start, char quote, bool allowNewline)
    {
        var i = start + 1;
        while (i < source.Length)
        {
            var ch = source[i];
            if (ch == '\\')
            {
                i += 2;
                continue;
            }

            if (ch == quote)
            {
                return i + 1;
            }

            if (!allowNewline && (ch == '\n' || ch == '\r'))
            {
                return i;
            }

            i++;
        }

        return source.Length;
    }

    private static int ScanNumber(string source, int start)
    {
        var i = start;
        if (source[i] == '0' && i + 1 < source.Length && (source[i + 1] == 'x' || source[i + 1] == 'X'
                                                           || source[i + 1] == 'b' || source[i + 1] == 'B'))
        {
            i += 2;
            while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_'))
            {
                i++;
            }

            return i;
        }

        var seenDot = false;
        while (i < source.Length)
        {
            var ch = source[i];
            if (char.IsDigit(ch) || ch == '_')
            {
                i++;
                continue;
            }

            if (ch == '.' && !seenDot && i + 1 < source.Length && char.IsDigit(source[i + 1]))
            {
                seenDot = true;
                i++;
                continue;
            }

            if ((ch == 'e' || ch == 'E') && i + 1 < source.Length)
            {
                var save = i;
                i++;
                if (i < source.Length && (source[i] == '+' || source[i] == '-'))
                {
                    i++;
                }

                if (i < source.Length && char.IsDigit(source[i]))
                {
                    while (i < source.Length && char.IsDigit(source[i]))
                    {
                        i++;
                    }

                    continue;
                }

                i = save;
            }

            break;
        }

        // 数字后缀：f/d/m/u/l 等。
        while (i < source.Length && char.IsLetter(source[i]))
        {
            i++;
        }

        return i;
    }

    private static bool IsIdentifierStart(char ch)
        => char.IsLetter(ch) || ch == '_' || ch == '@';

    private static bool IsIdentifierPart(char ch)
        => char.IsLetterOrDigit(ch) || ch == '_';
}

/// <summary>
/// Python 轻量词法分析：关键字、内置函数、字符串（含三引号与前缀）、注释、数字、方法/变量。
/// </summary>
public static class PythonCodeTokenizer
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class",
        "continue", "def", "del", "elif", "else", "except", "finally", "for", "from", "global",
        "if", "import", "in", "is", "lambda", "nonlocal", "not", "or", "pass", "raise", "return",
        "try", "while", "with", "yield", "match", "case"
    };

    private static readonly HashSet<string> Builtins = new(StringComparer.Ordinal)
    {
        "print", "len", "range", "int", "float", "str", "bool", "list", "dict", "tuple", "set",
        "sum", "min", "max", "abs", "round", "enumerate", "zip", "open", "sorted", "reversed",
        "isinstance", "type", "super", "format", "map", "filter", "any", "all", "bytes",
        "bytearray", "id", "hash", "iter", "next", "getattr", "setattr", "hasattr",
        "Exception", "ValueError", "RuntimeError", "TypeError", "KeyError", "IndexError",
        "ZeroDivisionError", "AttributeError", "NotImplementedError"
    };

    private static readonly HashSet<char> StringPrefixes = new()
    {
        'r', 'R', 'b', 'B', 'f', 'F', 'u', 'U'
    };

    public static IReadOnlyList<CodeToken> Tokenize(string? text)
    {
        var source = text ?? string.Empty;
        var tokens = new List<CodeToken>();
        var i = 0;

        while (i < source.Length)
        {
            var ch = source[i];

            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (ch == '#')
            {
                var end = LineEnd(source, i);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Comment));
                i = end;
                continue;
            }

            if (ch == '"' || ch == '\'')
            {
                var end = ScanPythonString(source, i, i);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.String));
                i = end;
                continue;
            }

            if (char.IsDigit(ch) || (ch == '.' && i + 1 < source.Length && char.IsDigit(source[i + 1])))
            {
                var end = ScanNumber(source, i);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Number));
                i = end;
                continue;
            }

            if (ch == '@')
            {
                var end = i + 1;
                while (end < source.Length && (char.IsLetterOrDigit(source[end]) || source[end] == '_' || source[end] == '.'))
                {
                    end++;
                }

                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Method));
                i = end;
                continue;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                var end = i + 1;
                while (end < source.Length && (char.IsLetterOrDigit(source[end]) || source[end] == '_'))
                {
                    end++;
                }

                var word = source.Substring(i, end - i);

                // 字符串前缀：r"..." / f'...' / rb"..." 等
                if (end < source.Length && (source[end] == '"' || source[end] == '\'')
                    && word.Length <= 2 && word.All(c => StringPrefixes.Contains(c)))
                {
                    var stringEnd = ScanPythonString(source, i, end);
                    tokens.Add(new CodeToken(i, stringEnd - i, CodeTokenKind.String));
                    i = stringEnd;
                    continue;
                }

                var kind = ClassifyIdentifier(source, end, word);
                tokens.Add(new CodeToken(i, word.Length, kind));
                i = end;
                continue;
            }

            i++;
        }

        return tokens;
    }

    private static CodeTokenKind ClassifyIdentifier(string source, int end, string word)
    {
        if (Keywords.Contains(word))
        {
            return CodeTokenKind.Keyword;
        }

        if (Builtins.Contains(word))
        {
            return CodeTokenKind.Method;
        }

        var next = NextNonSpace(source, end);
        if (next >= 0 && source[next] == '(')
        {
            return CodeTokenKind.Method;
        }

        return char.IsUpper(word[0]) ? CodeTokenKind.Type : CodeTokenKind.Variable;
    }

    private static int NextNonSpace(string source, int index)
    {
        while (index < source.Length && char.IsWhiteSpace(source[index]))
        {
            index++;
        }

        return index < source.Length ? index : -1;
    }

    private static int LineEnd(string source, int index)
    {
        var end = source.IndexOfAny(new[] { '\r', '\n' }, index);
        return end < 0 ? source.Length : end;
    }

    /// <summary>quoteIndex 指向真正的引号，start 可能包含前缀字符。</summary>
    private static int ScanPythonString(string source, int start, int quoteIndex)
    {
        var quote = source[quoteIndex];
        var triple = quoteIndex + 2 < source.Length
                     && source[quoteIndex + 1] == quote
                     && source[quoteIndex + 2] == quote;

        var i = quoteIndex + (triple ? 3 : 1);
        var closed = false;
        while (i < source.Length)
        {
            var ch = source[i];
            if (ch == '\\')
            {
                i += 2;
                continue;
            }

            if (triple)
            {
                if (ch == quote && i + 2 < source.Length && source[i + 1] == quote && source[i + 2] == quote)
                {
                    i += 3;
                    closed = true;
                    break;
                }

                i++;
                continue;
            }

            if (ch == quote)
            {
                i++;
                closed = true;
                break;
            }

            if (ch == '\n' || ch == '\r')
            {
                break;
            }

            i++;
        }

        if (!closed && triple)
        {
            return source.Length;
        }

        return Math.Min(i, source.Length);
    }

    private static int ScanNumber(string source, int start)
    {
        var i = start;
        if (source[i] == '0' && i + 1 < source.Length && (source[i + 1] == 'x' || source[i + 1] == 'X'
                                                           || source[i + 1] == 'b' || source[i + 1] == 'B'
                                                           || source[i + 1] == 'o' || source[i + 1] == 'O'))
        {
            i += 2;
            while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_'))
            {
                i++;
            }

            return i;
        }

        var seenDot = false;
        while (i < source.Length)
        {
            var ch = source[i];
            if (char.IsDigit(ch) || ch == '_')
            {
                i++;
                continue;
            }

            if (ch == '.' && !seenDot && i + 1 < source.Length && char.IsDigit(source[i + 1]))
            {
                seenDot = true;
                i++;
                continue;
            }

            break;
        }

        if (i < source.Length && (source[i] == 'e' || source[i] == 'E'))
        {
            var save = i;
            i++;
            if (i < source.Length && (source[i] == '+' || source[i] == '-'))
            {
                i++;
            }

            if (i < source.Length && char.IsDigit(source[i]))
            {
                while (i < source.Length && char.IsDigit(source[i]))
                {
                    i++;
                }
            }
            else
            {
                i = save;
            }
        }

        if (i < source.Length && (source[i] == 'j' || source[i] == 'J'))
        {
            i++;
        }

        return i;
    }
}
