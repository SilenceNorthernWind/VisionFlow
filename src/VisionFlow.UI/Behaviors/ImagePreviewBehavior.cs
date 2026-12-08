using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VisionFlow.UI.Views;

namespace VisionFlow.UI.Behaviors;

/// <summary>让预览 Image 双击后打开全屏图像查看器。</summary>
public static class ImagePreviewBehavior
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(ImagePreviewBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static void SetIsEnabled(DependencyObject element, bool value)
        => element.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(DependencyObject element)
        => (bool)element.GetValue(IsEnabledProperty);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
        {
            return;
        }

        if (e.NewValue is true)
        {
            image.MouseLeftButtonDown += OnMouseLeftButtonDown;
            image.ToolTip ??= "双击放大查看";
            image.Cursor = Cursors.Hand;
        }
        else
        {
            image.MouseLeftButtonDown -= OnMouseLeftButtonDown;
            image.ClearValue(FrameworkElement.CursorProperty);
        }
    }

    private static void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not Image image || image.Source is null)
        {
            return;
        }

        e.Handled = true;

        var title = image.Tag as string;
        var window = new ImagePreviewWindow(image.Source, title);
        var owner = Window.GetWindow(image);
        if (owner is not null)
        {
            window.Owner = owner;
        }

        window.ShowDialog();
    }
}
