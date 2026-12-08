using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using VisionFlow.Core.Models;

namespace VisionFlow.UI.Converters;

public sealed class NodeStatusToBrushConverter : IValueConverter
{
    private static readonly Dictionary<NodeRunStatus, Brush> Brushes = new()
    {
        [NodeRunStatus.Idle] = Freeze("#5A6B78"),
        [NodeRunStatus.Waiting] = Freeze("#90A4AE"),
        [NodeRunStatus.Running] = Freeze("#29B6F6"),
        [NodeRunStatus.Succeeded] = Freeze("#66BB6A"),
        [NodeRunStatus.Failed] = Freeze("#EF5350"),
        [NodeRunStatus.Skipped] = Freeze("#FFB74D"),
        [NodeRunStatus.Paused] = Freeze("#FFD54F"),
        [NodeRunStatus.Cancelled] = Freeze("#B0BEC5")
    };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is NodeRunStatus status && Brushes.TryGetValue(status, out var brush)
            ? brush
            : Brushes[NodeRunStatus.Idle];

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;

    internal static Brush Freeze(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}

public sealed class LogLevelToBrushConverter : IValueConverter
{
    private static readonly Brush Error = NodeStatusToBrushConverter.Freeze("#EF5350");
    private static readonly Brush Warn = NodeStatusToBrushConverter.Freeze("#FFB74D");
    private static readonly Brush Debug = NodeStatusToBrushConverter.Freeze("#78909C");
    private static readonly Brush Info = NodeStatusToBrushConverter.Freeze("#90A4AE");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var level = value as string ?? string.Empty;
        return level.ToUpperInvariant() switch
        {
            "ERROR" or "FATAL" => Error,
            "WARN" or "WARNING" => Warn,
            "DEBUG" => Debug,
            _ => Info
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
