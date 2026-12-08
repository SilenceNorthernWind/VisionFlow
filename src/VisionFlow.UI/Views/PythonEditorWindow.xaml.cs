using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Scripting;
using VisionFlow.UI.Imaging;
using Window = System.Windows.Window;

namespace VisionFlow.UI.Views;

/// <summary>
/// 内嵌 Python 编辑器：双击 Python 脚本节点打开，支持常用库/ctx 成员提示、按上游缓存输入预运行，
/// 并把 value / text / result 与输出图像可视化。
/// </summary>
public partial class PythonEditorWindow : Window
{
    private readonly IReadOnlyDictionary<string, object?> _inputs;
    private IReadOnlyList<PythonCompletionItem> _completionItems = Array.Empty<PythonCompletionItem>();
    private int _completionReplaceStart;
    private int _completionReplaceLength;
    private bool _suppressTextEvents;
    private int _completionVersion;

    public PythonEditorWindow(
        string nodeName,
        string script,
        string pythonPath,
        string workingDirectory,
        int timeoutMs,
        string packagePaths = "",
        IReadOnlyDictionary<string, object?>? inputs = null)
    {
        InitializeComponent();

        _inputs = inputs ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        HeaderText.Text = string.IsNullOrWhiteSpace(nodeName) ? "Python 脚本节点" : nodeName;
        CodeBox.Text = script ?? string.Empty;
        PythonPathBox.Text = string.IsNullOrWhiteSpace(pythonPath) ? "python" : pythonPath;
        WorkingDirectoryBox.Text = workingDirectory ?? string.Empty;
        PackagePathsBox.Text = packagePaths ?? string.Empty;
        TimeoutBox.Text = Math.Clamp(timeoutMs, 500, 600_000).ToString(CultureInfo.InvariantCulture);
        UpdateEffectiveDirectory();

        InputSummaryText.Text = _inputs.Count == 0
            ? "无（将以空输入运行）"
            : $"{_inputs.Count} 个端口：{string.Join(", ", _inputs.Keys)}";

        RunOutputText.Text = _inputs.Count == 0
            ? "尚无上游缓存输入，点击“运行”会以空输入执行脚本。"
            : $"已载入 {_inputs.Count} 个上游缓存输入，可点击“运行”查看 value / text 输出。";
    }

    public string ScriptCode => CodeBox.Text;

    public string PythonPath => PythonPathBox.Text;

    public string WorkingDirectory => WorkingDirectoryBox.Text;

    public string PackagePaths => PackagePathsBox.Text;

    private void OnWorkingDirectoryTextChanged(object sender, TextChangedEventArgs e) => UpdateEffectiveDirectory();

    /// <summary>把“留空即默认”的规则显式显示出来，避免用户不知道该把自建模块放到哪。</summary>
    private void UpdateEffectiveDirectory()
    {
        if (EffectiveDirectoryText is null)
        {
            return;
        }

        var effective = PythonRunner.ResolveWorkingDirectory(WorkingDirectoryBox.Text)
            .TrimEnd('\\', '/');
        EffectiveDirectoryText.Text = effective + @"\run_<时间戳>";
        EffectiveDirectoryText.ToolTip = effective;
    }

    public int TimeoutMs
        => int.TryParse(TimeoutBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, 500, 600_000)
            : 60_000;

    private void OnCopyRunOutputClick(object sender, RoutedEventArgs e)
    {
        var builder = new StringBuilder();
        builder.AppendLine(StatusText.Text);
        if (!string.IsNullOrWhiteSpace(RunOutputText.Text))
        {
            builder.AppendLine(RunOutputText.Text);
        }

        try
        {
            Clipboard.SetText(builder.ToString());
            StatusText.Text = "已复制运行结果与报错";
            StatusText.Foreground = ThemeBrush("SuccessBrush", Brushes.Green);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"复制失败：{ex.Message}";
            StatusText.Foreground = ThemeBrush("DangerBrush", Brushes.Red);
        }
    }

    private async void OnRunClick(object sender, RoutedEventArgs e)
    {
        CloseCompletion();
        RunButton.IsEnabled = false;
        StatusText.Text = "正在运行 Python…";
        StatusText.Foreground = ThemeBrush("TextMutedBrush", Brushes.Gray);

        try
        {
            var plainInputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var images = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);

            foreach (var (key, value) in _inputs)
            {
                switch (value)
                {
                    case OpenCvImagePayload payload:
                        images[key] = payload.Mat;
                        break;
                    case Mat mat:
                        images[key] = mat;
                        break;
                    default:
                        plainInputs[key] = value;
                        break;
                }
            }

            var execution = await PythonRunner.RunAsync(
                PythonPath,
                ScriptCode,
                plainInputs,
                images,
                TimeoutMs,
                WorkingDirectory,
                CancellationToken.None,
                PythonRunner.SplitPaths(PackagePaths));

            if (!execution.Success)
            {
                var details = new StringBuilder();
                details.AppendLine("运行失败：");
                if (!string.IsNullOrWhiteSpace(execution.Error))
                {
                    details.AppendLine(execution.Error);
                }

                if (!string.IsNullOrWhiteSpace(execution.StdErr))
                {
                    details.AppendLine(execution.StdErr);
                }

                if (!string.IsNullOrWhiteSpace(execution.WorkingDirectory))
                {
                    details.AppendLine();
                    details.AppendLine("运行目录：" + execution.WorkingDirectory);
                }

                if (IsImportError(execution))
                {
                    details.AppendLine();
                    details.AppendLine("导入失败排查：");
                    details.AppendLine("  1. 确认解释器 " + PythonPath + " 已安装该包（pip install 包名）；");
                    details.AppendLine("  2. 或在上方“第三方包路径”填写该包的 site-packages 目录，多个用 ; 分隔；");
                    details.AppendLine("  3. 自建 .py 模块直接放在运行目录下即可直接 import。");
                }

                if (execution.Logs.Count > 0)
                {
                    details.AppendLine();
                    details.AppendLine("日志:");
                    foreach (var log in execution.Logs)
                    {
                        details.AppendLine("  " + log);
                    }
                }

                RunOutputText.Text = details.ToString();
                RunImage.Source = null;
                StatusText.Text = $"运行失败：{execution.Error}";
                StatusText.Foreground = ThemeBrush("DangerBrush", Brushes.Red);
                return;
            }

            ShowRunResult(execution);
            StatusText.Text = $"运行完成：{execution.Outputs.Count} 个输出端口，{execution.Logs.Count} 条日志。";
            StatusText.Foreground = ThemeBrush("SuccessBrush", Brushes.Green);
        }
        catch (Exception ex)
        {
            RunOutputText.Text = $"运行失败：{ex.Message}{Environment.NewLine}{ex}";
            RunImage.Source = null;
            StatusText.Text = $"运行失败：{ex.Message}";
            StatusText.Foreground = ThemeBrush("DangerBrush", Brushes.Red);
        }
        finally
        {
            RunButton.IsEnabled = true;
        }
    }

    private static bool IsImportError(PythonExecutionResult execution)
        => (execution.Error ?? string.Empty).Contains("ModuleNotFoundError", StringComparison.Ordinal)
           || (execution.Error ?? string.Empty).Contains("ImportError", StringComparison.Ordinal)
           || execution.StdErr.Contains("ModuleNotFoundError", StringComparison.Ordinal)
           || execution.StdErr.Contains("ImportError", StringComparison.Ordinal);

    private void ShowRunResult(PythonExecutionResult execution)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(execution.WorkingDirectory))
        {
            builder.AppendLine("运行目录: " + execution.WorkingDirectory);
            builder.AppendLine();
        }

        builder.AppendLine("返回值 result:");
        builder.AppendLine("  " + FormatValue(execution.ReturnValue));
        builder.AppendLine();

        if (execution.Outputs.Count == 0)
        {
            builder.AppendLine("输出端口: <无>");
        }
        else
        {
            builder.AppendLine("输出端口:");
            foreach (var (port, value) in execution.Outputs.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.AppendLine($"  {port} = {FormatValue(value)}");
            }
        }

        if (execution.Logs.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("日志:");
            foreach (var log in execution.Logs)
            {
                builder.AppendLine("  " + log);
            }
        }

        if (execution.Metrics.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("指标:");
            foreach (var (name, value) in execution.Metrics.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.AppendLine($"  {name} = {value.ToString("0.###", CultureInfo.InvariantCulture)}");
            }
        }

        RunOutputText.Text = builder.ToString();

        var image = execution.Outputs.TryGetValue("Image", out var imageValue)
            ? imageValue
            : execution.Outputs.Values.OfType<OpenCvImagePayload>().FirstOrDefault();
        RunImage.Source = MatPreview.ToBitmapSource(image);
    }

    private static string FormatValue(object? value)
    {
        return value switch
        {
            null => "<null>",
            string text => $"\"{text}\"",
            bool flag => flag ? "true" : "false",
            VisionFlow.Core.Models.IImagePayload payload => $"<image {payload.Width}×{payload.Height}×{payload.Channels}>",
            OpenCvSharp.Mat mat => $"<image {mat.Width}×{mat.Height}×{mat.Channels()}>",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => value.ToString() ?? string.Empty
        };
    }

    private void OnCodePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            OnRunClick(sender, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ShowCompletions(memberOnly: false);
            e.Handled = true;
            return;
        }

        if (!CompletionPopup.IsOpen)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                CloseCompletion();
                e.Handled = true;
                break;
            case Key.Down:
                MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
            case Key.Tab:
                InsertSelectedCompletion();
                e.Handled = true;
                break;
        }
    }

    private void OnCodeTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextEvents)
        {
            return;
        }

        if (CompletionPopup.IsOpen)
        {
            FilterCompletions();
            return;
        }

        var caret = CodeBox.CaretIndex;
        if (caret > 0 && CodeBox.Text.Length >= caret && CodeBox.Text[caret - 1] == '.')
        {
            ShowCompletions(memberOnly: true);
        }
    }

    private void ShowCompletions(bool memberOnly)
    {
        var version = ++_completionVersion;
        var code = CodeBox.Text;
        var caret = CodeBox.CaretIndex;
        var start = caret;
        while (start > 0 && (char.IsLetterOrDigit(code[start - 1]) || code[start - 1] == '_'))
        {
            start--;
        }

        var prefix = code[start..caret];
        IReadOnlyList<PythonCompletionItem> items;

        if (memberOnly)
        {
            var owner = start >= 2 && code[start - 1] == '.'
                ? ReadIdentifierBefore(code, start - 1)
                : string.Empty;

            if (string.IsNullOrEmpty(owner))
            {
                CloseCompletion();
                return;
            }

            items = PythonCompletions.Members(owner, _inputs, code, start);
            if (items.Count == 0)
            {
                CloseCompletion();
                return;
            }

            _completionReplaceStart = start;
            _completionReplaceLength = prefix.Length;
        }
        else
        {
            items = PythonCompletions.All();
            _completionReplaceStart = start;
            _completionReplaceLength = prefix.Length;
        }

        if (version != _completionVersion || !string.Equals(code, CodeBox.Text, StringComparison.Ordinal))
        {
            return;
        }

        _completionItems = items;
        CompletionList.ItemsSource = items;
        CompletionList.SelectedIndex = 0;

        try
        {
            var rect = CodeBox.GetRectFromCharacterIndex(Math.Max(0, caret - 1), trailingEdge: true);
            CompletionPopup.HorizontalOffset = rect.Left + 6;
            CompletionPopup.VerticalOffset = rect.Bottom + 4;
        }
        catch
        {
            // 文本尚未布局时忽略定位异常。
        }

        CompletionPopup.IsOpen = true;
        CodeBox.Focus();
    }

    private static string ReadIdentifierBefore(string text, int dotIndex)
    {
        var end = dotIndex;
        var start = end;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_'))
        {
            start--;
        }

        return start < end ? text[start..end] : string.Empty;
    }

    private void FilterCompletions()
    {
        var caret = CodeBox.CaretIndex;
        var start = caret;
        while (start > 0 && (char.IsLetterOrDigit(CodeBox.Text[start - 1]) || CodeBox.Text[start - 1] == '_'))
        {
            start--;
        }

        var prefix = CodeBox.Text[start..caret];
        _completionReplaceStart = start;
        _completionReplaceLength = prefix.Length;

        var filtered = _completionItems
            .Where(i => i.InsertText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        || i.DisplayText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (filtered.Count == 0)
        {
            CloseCompletion();
            return;
        }

        CompletionList.ItemsSource = filtered;
        CompletionList.SelectedIndex = 0;
    }

    private void MoveSelection(int delta)
    {
        var count = CompletionList.Items.Count;
        if (count == 0) return;

        var index = Math.Clamp(CompletionList.SelectedIndex + delta, 0, count - 1);
        CompletionList.SelectedIndex = index;
        CompletionList.ScrollIntoView(CompletionList.SelectedItem);
    }

    private void InsertSelectedCompletion()
    {
        if (CompletionList.SelectedItem is not PythonCompletionItem item)
        {
            CloseCompletion();
            return;
        }

        var text = CodeBox.Text;
        var start = Math.Clamp(_completionReplaceStart, 0, text.Length);
        var length = Math.Clamp(_completionReplaceLength, 0, text.Length - start);

        var insertion = item.InsertText;
        var caretAfter = start + insertion.Length;

        if (string.Equals(item.Kind, "方法", StringComparison.Ordinal))
        {
            insertion += "()";
            caretAfter = start + insertion.Length - 1;
        }

        var updated = text.Remove(start, length).Insert(start, insertion);

        _suppressTextEvents = true;
        CodeBox.Text = updated;
        CodeBox.CaretIndex = Math.Clamp(caretAfter, 0, updated.Length);
        _suppressTextEvents = false;

        CloseCompletion();
        CodeBox.Focus();
    }

    private void CloseCompletion()
    {
        CompletionPopup.IsOpen = false;
        _completionItems = Array.Empty<PythonCompletionItem>();
    }

    private void OnCompletionDoubleClick(object sender, MouseButtonEventArgs e)
    {
        InsertSelectedCompletion();
        e.Handled = true;
    }

    private void OnCompletionKeyDown(object sender, KeyEventArgs e) => OnCodePreviewKeyDown(sender, e);

    private void OnOkClick(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private static Brush ThemeBrush(string key, Brush fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? fallback;
}

internal sealed class PythonCompletionItem
{
    public PythonCompletionItem(string displayText, string insertText, string kind)
    {
        DisplayText = displayText;
        InsertText = insertText;
        Kind = kind;
    }

    public string DisplayText { get; }

    public string InsertText { get; }

    public string Kind { get; }
}

/// <summary>轻量的 Python 补全表：上下文成员 + 关键字/内置函数。</summary>
internal static class PythonCompletions
{
    private static readonly Dictionary<string, PythonCompletionItem[]> MemberMap = new(StringComparer.Ordinal)
    {
        ["ctx"] = new[]
        {
            Method("get_input", "get_input"),
            Method("get_image_path", "get_image_path"),
            Method("set_output", "set_output"),
            Method("set_metric", "set_metric"),
            Method("log", "log")
        },
        ["np"] = new[]
        {
            Method("array", "array"), Method("zeros", "zeros"), Method("ones", "ones"),
            Method("mean", "mean"), Method("max", "max"), Method("min", "min"),
            Method("arange", "arange"), Method("squeeze", "squeeze"), Method("reshape", "reshape")
        },
        ["cv2"] = new[]
        {
            Method("imread", "imread"), Method("imwrite", "imwrite"), Method("cvtColor", "cvtColor"),
            Method("threshold", "threshold"), Method("findContours", "findContours"),
            Method("resize", "resize"), Method("rectangle", "rectangle"), Method("putText", "putText"),
            Method("imencode", "imencode"), Method("imdecode", "imdecode")
        },
        ["json"] = new[]
        {
            Method("dumps", "dumps"), Method("loads", "loads"), Method("dump", "dump"), Method("load", "load")
        },
        ["os"] = new[]
        {
            Variable("path", "path"), Method("getcwd", "getcwd"), Method("listdir", "listdir"),
            Method("makedirs", "makedirs"), Variable("environ", "environ")
        },
        ["math"] = new[]
        {
            Variable("pi", "pi"), Method("sqrt", "sqrt"), Method("sin", "sin"),
            Method("cos", "cos"), Method("floor", "floor"), Method("ceil", "ceil")
        },
        ["base64"] = new[]
        {
            Method("b64encode", "b64encode"), Method("b64decode", "b64decode")
        }
    };

    private static readonly PythonCompletionItem[] GlobalItems = BuildGlobalItems();

    public static IReadOnlyList<PythonCompletionItem> Members(string owner)
        => MemberMap.TryGetValue(owner, out var items) ? items : Array.Empty<PythonCompletionItem>();

    /// <summary>
    /// 点号补全：先查内置成员表；如果 owner 是“value = ctx.get_input("端口")”
    /// 里的变量，则按上游运行期值类型补全（字符串/数值/列表/字典等）。
    /// </summary>
    public static IReadOnlyList<PythonCompletionItem> Members(
        string owner,
        IReadOnlyDictionary<string, object?>? inputs,
        string code,
        int prefixStart)
    {
        var builtin = Members(owner);
        if (builtin.Count > 0) return builtin;

        var value = ResolveValue(owner, inputs, code, prefixStart);
        if (value is null) return Array.Empty<PythonCompletionItem>();

        return value switch
        {
            string => StringMembers,
            bool => BoolMembers,
            float or double or decimal => FloatMembers,
            int or long or short or byte => IntMembers,
            IDictionary => DictMembers,
            IEnumerable => ListMembers,
            _ => EmptyMembers
        };
    }

    public static IReadOnlyList<PythonCompletionItem> All() => GlobalItems;

    private static object? ResolveValue(
        string owner,
        IReadOnlyDictionary<string, object?>? inputs,
        string code,
        int prefixStart)
    {
        if (inputs is null || inputs.Count == 0) return null;

        var head = code[..Math.Clamp(prefixStart, 0, code.Length)];

        if (!string.IsNullOrEmpty(owner))
        {
            var pattern = "\\b" + Regex.Escape(owner)
                          + "\\s*=\\s*ctx\\.get_input\\(\\s*[\"'](?<port>[^\"']+)[\"']";
            var match = Regex.Matches(head, pattern).Cast<Match>().LastOrDefault();
            if (match is not null && inputs.TryGetValue(match.Groups["port"].Value, out var value))
            {
                return value;
            }
        }

        var tail = code[..Math.Max(0, prefixStart - 1)];
        var inline = Regex.Match(tail, "ctx\\.get_input\\(\\s*[\"'](?<port>[^\"']+)[\"']\\s*\\)\\s*$");
        if (inline.Success && inputs.TryGetValue(inline.Groups["port"].Value, out var inlineValue))
        {
            return inlineValue;
        }

        return null;
    }

    private static readonly PythonCompletionItem[] EmptyMembers = Array.Empty<PythonCompletionItem>();

    private static readonly PythonCompletionItem[] StringMembers =
    {
        Variable("real", "real"), Variable("imag", "imag"),
        Method("upper", "upper"), Method("lower", "lower"), Method("strip", "strip"),
        Method("lstrip", "lstrip"), Method("rstrip", "rstrip"), Method("split", "split"),
        Method("replace", "replace"), Method("startswith", "startswith"),
        Method("endswith", "endswith"), Method("find", "find"), Method("format", "format"),
        Method("join", "join"), Method("encode", "encode"), Method("decode", "decode"),
        Method("isdigit", "isdigit"), Method("isalpha", "isalpha")
    };

    private static readonly PythonCompletionItem[] BoolMembers =
    {
        Variable("real", "real"), Variable("imag", "imag"),
        Method("bit_length", "bit_length")
    };

    private static readonly PythonCompletionItem[] FloatMembers =
    {
        Variable("real", "real"), Variable("imag", "imag"),
        Method("is_integer", "is_integer"), Method("as_integer_ratio", "as_integer_ratio"),
        Method("hex", "hex")
    };

    private static readonly PythonCompletionItem[] IntMembers =
    {
        Variable("real", "real"), Variable("imag", "imag"),
        Method("bit_length", "bit_length"), Method("to_bytes", "to_bytes"),
        Method("as_integer_ratio", "as_integer_ratio")
    };

    private static readonly PythonCompletionItem[] DictMembers =
    {
        Method("get", "get"), Method("keys", "keys"), Method("values", "values"),
        Method("items", "items"), Method("update", "update"), Method("pop", "pop"),
        Method("setdefault", "setdefault")
    };

    private static readonly PythonCompletionItem[] ListMembers =
    {
        Method("append", "append"), Method("extend", "extend"), Method("insert", "insert"),
        Method("remove", "remove"), Method("pop", "pop"), Method("sort", "sort"),
        Method("reverse", "reverse"), Method("count", "count"), Method("index", "index"),
        Method("copy", "copy")
    };

    private static PythonCompletionItem[] BuildGlobalItems()
    {
        var items = new List<PythonCompletionItem>
        {
            Variable("ctx", "ctx")
        };

        foreach (var name in new[] { "np", "cv2", "json", "os", "math", "base64" })
        {
            items.Add(Variable(name, name));
        }

        foreach (var keyword in new[]
                 {
                     "if", "elif", "else", "for", "while", "def", "return", "import", "from", "as",
                     "try", "except", "finally", "raise", "with", "in", "not", "and", "or", "None",
                     "True", "False", "lambda", "class"
                 })
        {
            items.Add(new PythonCompletionItem(keyword, keyword, "关键字"));
        }

        foreach (var builtin in new[]
                 {
                     "print", "len", "range", "float", "int", "str", "bool", "list", "dict", "tuple",
                     "set", "sum", "min", "max", "abs", "round", "enumerate", "zip", "open"
                 })
        {
            items.Add(Method(builtin, builtin));
        }

        return items.ToArray();
    }

    private static PythonCompletionItem Method(string display, string insert)
        => new(display, insert, "方法");

    private static PythonCompletionItem Variable(string display, string insert)
        => new(display, insert, "变量");
}
