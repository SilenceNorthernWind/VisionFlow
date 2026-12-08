using System.Globalization;
using System.Windows;
using System.Windows.Media;
using VisionFlow.Core.Diagnostics;

namespace VisionFlow.UI.Controls;

/// <summary>
/// 轻量火焰图渲染器：按 span 起止时间横向铺开、按调用深度纵向堆叠。
/// 直接 OnRender 绘制，避免为每个 span 创建 UI 元素，几千个采样点也能流畅显示。
/// </summary>
public sealed class FlameGraph : FrameworkElement
{
    private static readonly Dictionary<string, Brush> Palette = new(StringComparer.OrdinalIgnoreCase)
    {
        ["run"] = Freeze("#3F7FD6"),
        ["node"] = Freeze("#26A69A"),
        ["algorithm"] = Freeze("#FFB74D"),
        ["pack"] = Freeze("#8D6E63"),
        ["render"] = Freeze("#AB47BC"),
        ["ui"] = Freeze("#66BB6A")
    };

    private static readonly Brush DefaultBrush = Freeze("#78909C");
    private static readonly Pen Outline = CreatePen();

    public static readonly DependencyProperty SnapshotProperty = DependencyProperty.Register(
        nameof(Snapshot),
        typeof(PerfSnapshot),
        typeof(FlameGraph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public PerfSnapshot? Snapshot
    {
        get => (PerfSnapshot?)GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var snapshot = Snapshot;
        if (snapshot is null || snapshot.Spans.Count == 0 || snapshot.TotalMs <= 0)
        {
            return;
        }

        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 1 || height <= 1) return;

        var spans = snapshot.Spans;
        var maxDepth = spans.Max(s => s.Depth);
        var lane = Math.Max(4, Math.Min(20, (height - 2) / Math.Max(1, maxDepth + 1)));

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface("Segoe UI");

        foreach (var span in spans.OrderBy(s => s.Depth))
        {
            var x = (span.StartMs - snapshot.OriginMs) / snapshot.TotalMs * width;
            var w = Math.Max(1.2, span.DurationMs / snapshot.TotalMs * width);
            var y = span.Depth * lane;
            var rect = new Rect(x, y, w, Math.Max(2, lane - 1));

            var brush = Palette.TryGetValue(span.Category, out var found) ? found : DefaultBrush;
            dc.DrawRectangle(brush, Outline, rect);

            if (w > 64 && lane >= 11)
            {
                var text = new FormattedText(
                    $"{span.Name} {span.DurationMs:0.#}ms",
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    Math.Min(9.5, lane - 2),
                    Brushes.White,
                    dpi)
                {
                    MaxTextWidth = Math.Max(0, w - 8),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };

                dc.DrawText(text, new Point(x + 4, y + Math.Max(0, (lane - text.Height) / 2)));
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        return new Size(
            double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 220 : availableSize.Height);
    }

    private static Brush Freeze(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static Pen CreatePen()
    {
        var pen = new Pen(Freeze("#14000000"), 0.6);
        pen.Freeze();
        return pen;
    }
}
