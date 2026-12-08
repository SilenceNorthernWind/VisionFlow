using System.Windows.Media;

namespace VisionFlow.UI.ViewModels;

/// <summary>标注类别色板，与画布绘制使用同一组颜色。</summary>
public static class AnnotationPalette
{
    private static readonly Color[] Colors =
    {
        Color.FromRgb(0x5B, 0xD8, 0xE8), Color.FromRgb(0x66, 0xBB, 0x6A),
        Color.FromRgb(0xFF, 0xB7, 0x4D), Color.FromRgb(0xEF, 0x53, 0x50),
        Color.FromRgb(0xAB, 0x47, 0xBC), Color.FromRgb(0x29, 0xB6, 0xF6),
        Color.FromRgb(0xFF, 0xD5, 0x4F), Color.FromRgb(0x8D, 0x6E, 0x63),
        Color.FromRgb(0x4D, 0xB6, 0xAC), Color.FromRgb(0xFF, 0x8A, 0x65)
    };

    private static readonly SolidColorBrush[] Brushes = Colors.Select(color =>
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }).ToArray();

    public static Brush BrushFor(int classId)
    {
        var index = Math.Abs(classId) % Brushes.Length;
        return Brushes[index];
    }
}
