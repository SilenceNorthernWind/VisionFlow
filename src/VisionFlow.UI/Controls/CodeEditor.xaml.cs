using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using VisionFlow.Algorithms.Scripting;

namespace VisionFlow.UI.Controls;

/// <summary>编辑器语法类型。</summary>
public enum CodeSyntaxLanguage
{
    CSharp,
    Python
}

/// <summary>
/// 代码编辑器：行号栏 + 语法着色层 + 透明前景的 TextBox。
/// 着色层与编辑框共用字体与内边距，滚动时同步偏移，编辑行为仍由 TextBox 负责。
/// </summary>
public partial class CodeEditor : UserControl
{
    private static readonly Brush PlainBrush = Freeze(0xD4, 0xD4, 0xD4);
    private static readonly Brush KeywordBrush = Freeze(0x56, 0x9C, 0xD6);
    private static readonly Brush TypeBrush = Freeze(0x4E, 0xC9, 0xB0);
    private static readonly Brush StringBrush = Freeze(0xCE, 0x91, 0x78);
    private static readonly Brush CommentBrush = Freeze(0x6A, 0x99, 0x55);
    private static readonly Brush NumberBrush = Freeze(0xB5, 0xCE, 0xA8);
    private static readonly Brush MethodBrush = Freeze(0xDC, 0xDC, 0xAA);
    private static readonly Brush VariableBrush = Freeze(0x9C, 0xDC, 0xFE);
    private static readonly Brush PreprocessorBrush = Freeze(0xC5, 0x86, 0xC0);

    private ScrollViewer? _innerScroll;
    private CodeSyntaxLanguage _syntaxLanguage = CodeSyntaxLanguage.CSharp;

    public CodeEditor()
    {
        InitializeComponent();

        EditorBox.TextChanged += OnInnerTextChanged;
        EditorBox.PreviewKeyDown += OnInnerPreviewKeyDown;
        EditorBox.Loaded += OnEditorBoxLoaded;
    }

    /// <summary>文本变化事件，转发给宿主编辑器窗口。</summary>
    public event TextChangedEventHandler? TextChanged;

    /// <summary>键盘预览事件，转发给宿主编辑器窗口的补全逻辑。</summary>
    public new event KeyEventHandler? PreviewKeyDown;

    public CodeSyntaxLanguage SyntaxLanguage
    {
        get => _syntaxLanguage;
        set
        {
            if (_syntaxLanguage == value)
            {
                return;
            }

            _syntaxLanguage = value;
            Refresh();
        }
    }

    public string Text
    {
        get => EditorBox.Text;
        set
        {
            if (!string.Equals(EditorBox.Text, value, StringComparison.Ordinal))
            {
                EditorBox.Text = value ?? string.Empty;
            }

            Refresh();
        }
    }

    public int CaretIndex
    {
        get => EditorBox.CaretIndex;
        set => EditorBox.CaretIndex = Math.Clamp(value, 0, EditorBox.Text.Length);
    }

    public new bool Focus() => EditorBox.Focus();

    /// <summary>返回字符矩形（坐标已换算到本控件，供补全弹窗定位）。</summary>
    public Rect GetRectFromCharacterIndex(int index, bool trailingEdge)
    {
        var rect = EditorBox.GetRectFromCharacterIndex(Math.Clamp(index, 0, EditorBox.Text.Length), trailingEdge);
        if (rect.IsEmpty)
        {
            return rect;
        }

        try
        {
            var origin = EditorBox.TranslatePoint(new Point(0, 0), this);
            return new Rect(rect.X + origin.X, rect.Y + origin.Y, rect.Width, rect.Height);
        }
        catch
        {
            return rect;
        }
    }

    private void OnEditorBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (_innerScroll is not null)
        {
            return;
        }

        _innerScroll = EditorBox.Template.FindName("PART_ContentHost", EditorBox) as ScrollViewer;
        if (_innerScroll is not null)
        {
            _innerScroll.ScrollChanged += OnInnerScrollChanged;
            SyncScroll(_innerScroll.HorizontalOffset, _innerScroll.VerticalOffset);
        }

        Refresh();
    }

    private void OnInnerScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        SyncScroll(e.HorizontalOffset, e.VerticalOffset);
    }

    private void SyncScroll(double horizontal, double vertical)
    {
        if (GutterTransform is not null)
        {
            GutterTransform.Y = -vertical;
        }

        if (HighlightTransform is not null)
        {
            HighlightTransform.X = -horizontal;
            HighlightTransform.Y = -vertical;
        }
    }

    private void OnInnerTextChanged(object sender, TextChangedEventArgs e)
    {
        Refresh();
        TextChanged?.Invoke(this, e);
    }

    private void OnInnerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        PreviewKeyDown?.Invoke(this, e);
    }

    private void Refresh()
    {
        var text = EditorBox.Text ?? string.Empty;
        BuildHighlight(text);
        BuildGutter(text);
    }

    private void BuildHighlight(string text)
    {
        var tokens = _syntaxLanguage == CodeSyntaxLanguage.Python
            ? PythonCodeTokenizer.Tokenize(text)
            : CSharpCodeTokenizer.Tokenize(text);

        var inlines = HighlightText.Inlines;
        inlines.Clear();

        var position = 0;
        foreach (var token in tokens)
        {
            if (token.Start < position || token.Start >= text.Length)
            {
                continue;
            }

            if (token.Start > position)
            {
                AppendRun(inlines, text, position, token.Start - position, PlainBrush, false);
            }

            var length = Math.Min(token.Length, text.Length - token.Start);
            AppendRun(inlines, text, token.Start, length, BrushFor(token.Kind), token.Kind == CodeTokenKind.Comment);
            position = token.Start + length;
        }

        if (position < text.Length)
        {
            AppendRun(inlines, text, position, text.Length - position, PlainBrush, false);
        }

        if (inlines.Count == 0)
        {
            inlines.Add(new Run(string.Empty));
        }
    }

    private static void AppendRun(InlineCollection inlines, string text, int start, int length, Brush brush, bool italic)
    {
        if (length <= 0)
        {
            return;
        }

        var run = new Run(text.Substring(start, length)) { Foreground = brush };
        if (italic)
        {
            run.FontStyle = FontStyles.Italic;
        }

        inlines.Add(run);
    }

    private void BuildGutter(string text)
    {
        var lineCount = 1;
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                lineCount++;
            }
        }

        if (lineCount > 1 && text.EndsWith("\r", StringComparison.Ordinal))
        {
            lineCount--;
        }

        var builder = new StringBuilder(lineCount * 3);
        for (var line = 1; line <= lineCount; line++)
        {
            if (line > 1)
            {
                builder.Append('\n');
            }

            builder.Append(line);
        }

        GutterText.Text = builder.ToString();

        var digits = lineCount.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        GutterCanvas.Width = Math.Max(30, 14 + digits * 8);
    }

    private static Brush BrushFor(CodeTokenKind kind) => kind switch
    {
        CodeTokenKind.Keyword => KeywordBrush,
        CodeTokenKind.Type => TypeBrush,
        CodeTokenKind.String => StringBrush,
        CodeTokenKind.Comment => CommentBrush,
        CodeTokenKind.Number => NumberBrush,
        CodeTokenKind.Method => MethodBrush,
        CodeTokenKind.Variable => VariableBrush,
        CodeTokenKind.Preprocessor => PreprocessorBrush,
        _ => PlainBrush
    };

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
