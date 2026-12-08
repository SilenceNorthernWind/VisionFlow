using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using VisionFlow.Core.Models;

namespace VisionFlow.UI.Behaviors;

/// <summary>节点工具箱拖拽：从节点条目拖到画布即创建节点。</summary>
public static class PaletteDragBehavior
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(PaletteDragBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty DragStartProperty = DependencyProperty.RegisterAttached(
        "DragStart",
        typeof(Point?),
        typeof(PaletteDragBehavior),
        new PropertyMetadata(null));

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;

        if ((bool)e.NewValue)
        {
            element.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
            element.PreviewMouseMove += OnPreviewMouseMove;
        }
        else
        {
            element.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
            element.PreviewMouseMove -= OnPreviewMouseMove;
        }
    }

    private static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement element) return;
        element.SetValue(DragStartProperty, (Point?)e.GetPosition(element));
    }

    private static void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (element.GetValue(DragStartProperty) is not Point start)
        {
            return;
        }

        var position = e.GetPosition(element);
        if (Math.Abs(position.X - start.X) + Math.Abs(position.Y - start.Y) < 5)
        {
            return;
        }

        // 点击条目右侧的“+”按钮时不触发拖拽。
        if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        var descriptor = FindDataContext<NodeTypeDescriptor>(e.OriginalSource as DependencyObject);
        if (descriptor is null)
        {
            return;
        }

        element.SetValue(DragStartProperty, null);
        DragDrop.DoDragDrop(element, new DataObject(typeof(NodeTypeDescriptor), descriptor), DragDropEffects.Copy);
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = GetParent(current);
        }

        return null;
    }

    private static T? FindDataContext<T>(DependencyObject? current) where T : class
    {
        while (current is not null)
        {
            if (current is FrameworkElement element && element.DataContext is T match)
            {
                return match;
            }

            current = GetParent(current);
        }

        return null;
    }

    private static DependencyObject? GetParent(DependencyObject current)
    {
        if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
        {
            return System.Windows.Media.VisualTreeHelper.GetParent(current);
        }

        return LogicalTreeHelper.GetParent(current);
    }
}
