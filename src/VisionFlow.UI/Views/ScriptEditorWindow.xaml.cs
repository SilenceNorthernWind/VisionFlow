using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VisionFlow.Algorithms.Scripting;
using VisionFlow.Core.Scripting;
using VisionFlow.UI.Imaging;

namespace VisionFlow.UI.Views;

/// <summary>
/// 嵌入式 C# 脚本编辑器：双击脚本节点打开，支持成员补全、编译检查、按上游缓存输入试运行，
/// 并把 value / text / 各输出端口与图像结果可视化。
/// </summary>
public partial class ScriptEditorWindow : Window
{
    private readonly IReadOnlyDictionary<string, object?> _inputs;
    private IReadOnlyList<ScriptCompletionItem> _completionItems = Array.Empty<ScriptCompletionItem>();
    private int _completionReplaceStart;
    private int _completionReplaceLength;
    private bool _suppressTextEvents;
    private int _completionVersion;

    public ScriptEditorWindow(
        string nodeName,
        string code,
        string references,
        IReadOnlyDictionary<string, object?>? inputs = null)
    {
        InitializeComponent();

        _inputs = inputs ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        HeaderText.Text = string.IsNullOrWhiteSpace(nodeName) ? "脚本节点" : nodeName;
        CodeBox.Text = code ?? string.Empty;
        ReferencesBox.Text = references ?? string.Empty;
        ReferenceDirectoryText.Text =
            $"默认加载目录：{ScriptCompiler.EnsureReferenceDirectory()}（DLL 放进去后直接 using，无需填写引用）";
        RunOutputText.Text = _inputs.Count == 0
            ? "尚无上游缓存输入，点击“运行”会以空输入执行脚本。"
            : $"已载入 {_inputs.Count} 个上游缓存输入，可点击“运行”查看 value / text 输出。";
    }

    public string ScriptCode => CodeBox.Text;

    public string References => ReferencesBox.Text;

    private async void OnCompileClick(object sender, RoutedEventArgs e)
    {
        CompileButton.IsEnabled = false;
        StatusText.Text = "正在编译…";
        StatusText.Foreground = ThemeBrush("TextMutedBrush", Brushes.Gray);

        var code = ScriptCode;
        var references = References;

        try
        {
            var result = await Task.Run(() => ScriptCompiler.Compile(code, references));

            if (result.Success)
            {
                var warnings = result.Diagnostics.Where(d => !d.IsError).Select(d => d.ToString()).ToList();
                DiagnosticsList.ItemsSource = warnings;

                if (warnings.Count == 0)
                {
                    StatusText.Text = "编译通过，无警告。";
                    StatusText.Foreground = ThemeBrush("SuccessBrush", Brushes.Green);
                }
                else
                {
                    StatusText.Text = $"编译通过，有 {warnings.Count} 条警告。";
                    StatusText.Foreground = ThemeBrush("WarningBrush", Brushes.Orange);
                }

                return;
            }

            var diagnostics = result.Diagnostics.Count > 0
                ? result.Diagnostics.Select(d => d.ToString()).ToList()
                : new List<string> { result.Error ?? "编译失败。" };

            if (NeedsReferenceHint(result.Diagnostics))
            {
                diagnostics.Add(ReferenceHint());
            }

            DiagnosticsList.ItemsSource = diagnostics;
            StatusText.Text = result.Error ?? "编译失败。";
            StatusText.Foreground = ThemeBrush("DangerBrush", Brushes.Red);
        }
        catch (Exception ex)
        {
            DiagnosticsList.ItemsSource = new List<string> { ex.Message };
            StatusText.Text = $"编译检查失败：{ex.Message}";
            StatusText.Foreground = ThemeBrush("DangerBrush", Brushes.Red);
        }
        finally
        {
            CompileButton.IsEnabled = true;
        }
    }

    private async void OnRunClick(object sender, RoutedEventArgs e)
    {
        CloseCompletion();
        RunButton.IsEnabled = false;
        CompileButton.IsEnabled = false;
        StatusText.Text = "正在编译并运行…";
        StatusText.Foreground = ThemeBrush("TextMutedBrush", Brushes.Gray);

        var code = ScriptCode;
        var references = References;

        try
        {
            var compiled = await Task.Run(() => ScriptCompiler.Compile(code, references));
            if (!compiled.Success || compiled.Runner is null)
            {
                var diagnostics = compiled.Diagnostics.Select(d => d.ToString()).ToList();
                if (NeedsReferenceHint(compiled.Diagnostics))
                {
                    diagnostics.Add(ReferenceHint());
                }

                DiagnosticsList.ItemsSource = diagnostics;
                StatusText.Text = compiled.Error ?? "编译失败，无法运行。";
                StatusText.Foreground = ThemeBrush("DangerBrush", Brushes.Red);
                return;
            }

            var context = new ScriptContext
            {
                Inputs = _inputs,
                CancellationToken = CancellationToken.None
            };

            var returned = await Task.Run(() => compiled.Runner(context));

            DiagnosticsList.ItemsSource = compiled.Diagnostics
                .Where(d => !d.IsError)
                .Select(d => d.ToString())
                .ToList();

            ShowRunResult(returned, context);
            StatusText.Text = $"运行完成：{context.Outputs.Count} 个输出端口，{context.Logs.Count} 条日志。";
            StatusText.Foreground = ThemeBrush("SuccessBrush", Brushes.Green);
        }
        catch (Exception ex)
        {
            var detail = $"运行失败：{ex.Message}{Environment.NewLine}{ex}";
            if (IsMissingAssembly(ex))
            {
                detail += Environment.NewLine + Environment.NewLine + ReferenceHint();
            }

            RunOutputText.Text = detail;
            RunImage.Source = null;
            StatusText.Text = $"运行失败：{ex.Message}";
            StatusText.Foreground = ThemeBrush("DangerBrush", Brushes.Red);
        }
        finally
        {
            RunButton.IsEnabled = true;
            CompileButton.IsEnabled = true;
        }
    }

    private void ShowRunResult(object? returned, ScriptContext context)
    {
        var builder = new StringBuilder();
        builder.AppendLine("返回值 value:");
        builder.AppendLine("  " + FormatValue(returned));
        builder.AppendLine();

        builder.AppendLine("输出端口:");
        if (context.Outputs.Count == 0)
        {
            builder.AppendLine("  <无>");
        }
        else
        {
            foreach (var (port, value) in context.Outputs.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.AppendLine($"  {port} = {FormatValue(value)}");
                if (string.Equals(port, "Text", StringComparison.OrdinalIgnoreCase))
                {
                    builder.AppendLine("    （text 输出）");
                }
            }
        }

        if (context.Logs.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("日志:");
            foreach (var log in context.Logs)
            {
                builder.AppendLine("  " + log);
            }
        }

        if (context.Metrics.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("指标:");
            foreach (var (name, value) in context.Metrics.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.AppendLine($"  {name} = {value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
            }
        }

        RunOutputText.Text = builder.ToString();

        var image = context.Outputs.TryGetValue("Image", out var imageValue)
            ? imageValue
            : context.Outputs.Values.FirstOrDefault();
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
            IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            _ => value.ToString() ?? string.Empty
        };
    }

    private void OnCodePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ShowCompletions();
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
            ShowCompletions();
        }
    }

    private async void ShowCompletions()
    {
        var version = ++_completionVersion;
        var code = CodeBox.Text;
        var caret = CodeBox.CaretIndex;
        var references = References;

        IReadOnlyList<ScriptCompletionItem> items;
        try
        {
            var inputs = _inputs;
            items = await Task.Run(() => ScriptCompletionService.GetCompletions(code, caret, references, inputs));
        }
        catch
        {
            return;
        }

        if (version != _completionVersion || !string.Equals(code, CodeBox.Text, StringComparison.Ordinal))
        {
            return;
        }

        _completionItems = items;

        if (items.Count == 0)
        {
            CloseCompletion();
            return;
        }

        _completionReplaceStart = items[0].ReplaceStart;
        _completionReplaceLength = items[0].ReplaceLength;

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
        if (CompletionList.SelectedItem is not ScriptCompletionItem item)
        {
            CloseCompletion();
            return;
        }

        var text = CodeBox.Text;
        var start = Math.Clamp(_completionReplaceStart, 0, text.Length);
        var length = Math.Clamp(_completionReplaceLength, 0, text.Length - start);

        var insertion = item.InsertText;
        var caretAfter = start + insertion.Length;

        // 方法补全时补上一对括号，光标停在括号内。
        if (string.Equals(item.Kind, "方法", StringComparison.Ordinal))
        {
            var next = start + length < text.Length ? text[start + length] : '\0';
            if (next != '(')
            {
                insertion += "()";
                caretAfter = start + insertion.Length - 1;
            }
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
        _completionItems = Array.Empty<ScriptCompletionItem>();
    }

    private void OnCompletionDoubleClick(object sender, MouseButtonEventArgs e)
    {
        InsertSelectedCompletion();
        e.Handled = true;
    }

    private void OnCompletionKeyDown(object sender, KeyEventArgs e)
    {
        OnCodePreviewKeyDown(sender, e);
    }

    private void OnCopyRunOutputClick(object sender, RoutedEventArgs e)
    {
        var builder = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(StatusText.Text))
        {
            builder.AppendLine(StatusText.Text);
        }

        if (!string.IsNullOrWhiteSpace(RunOutputText.Text))
        {
            builder.AppendLine();
            builder.AppendLine(RunOutputText.Text);
        }

        if (DiagnosticsList.ItemsSource is System.Collections.IEnumerable diagnostics)
        {
            var items = diagnostics.Cast<object?>().Select(d => d?.ToString())
                .Where(text => !string.IsNullOrWhiteSpace(text)).ToList();
            if (items.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("诊断信息：");
                foreach (var item in items)
                {
                    builder.AppendLine(item);
                }
            }
        }

        var text = builder.ToString().TrimEnd();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
            StatusText.Text = "已复制运行结果到剪贴板";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"复制失败：{ex.Message}";
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnOpenReferenceDirectoryClick(object sender, RoutedEventArgs e)
    {
        var directory = ScriptCompiler.EnsureReferenceDirectory();
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true
            });

            StatusText.Text = $"已打开默认引用目录：{directory}";
            StatusText.Foreground = ThemeBrush("TextMutedBrush", Brushes.Gray);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"打开目录失败：{ex.Message}";
            StatusText.Foreground = ThemeBrush("DangerBrush", Brushes.Red);
        }
    }

    private static bool NeedsReferenceHint(IReadOnlyList<ScriptDiagnostic> diagnostics)
        => diagnostics.Any(d => d.IsError && d.Id is "CS0246" or "CS0234" or "CS0012" or "CS0103");

    private static string ReferenceHint()
        => $"提示：找不到类型或命名空间时，把依赖 DLL 放入默认目录 {ScriptCompiler.EnsureReferenceDirectory()}，"
           + "或在“引用程序集”里填写 DLL 所在目录。";

    private static bool IsMissingAssembly(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is FileNotFoundException or FileLoadException or TypeLoadException
                || current.Message.Contains("Could not load file or assembly", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Brush ThemeBrush(string key, Brush fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? fallback;
}
