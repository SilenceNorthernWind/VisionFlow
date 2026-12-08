using System.Globalization;
using System.Windows.Data;
using VisionFlow.UI.Imaging;

namespace VisionFlow.UI.Converters;

public sealed class ObjectToImageSourceConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => MatPreview.ToBitmapSource(value);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
