using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VisionFlow.Core.Models;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Behaviors;

/// <summary>
/// 画布交互：节点拖动、端口连线、Ctrl+滚轮缩放、从工具箱拖放节点。
/// 附着在画布内容面板上，鼠标坐标即为流程文档坐标（不受 LayoutTransform 缩放影响）。
/// </summary>
public static class CanvasInteractionBehavior
{
    private sealed class DragState
    {
        public NodeViewModel? Node { get; init; }

        public Point Start { get; init; }

        public double OriginX { get; init; }

        public double OriginY { get; init; }

        public bool IsDragging { get; set; }

        public bool UndoPushed { get; set; }
    }

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(CanvasInteractionBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty DragStateProperty = DependencyProperty.RegisterAttached(
        "DragState",
        typeof(DragState),
        typeof(CanvasInteractionBehavior),
        new PropertyMetadata(null));

    private static readonly DependencyProperty IsConnectingProperty = DependencyProperty.RegisterAttached(
        "IsConnecting",
        typeof(bool),
        typeof(CanvasInteractionBehavior),
        new PropertyMetadata(false));

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;

        if ((bool)e.NewValue)
        {
            element.MouseLeftButtonDown += OnMouseLeftButtonDown;
            element.MouseMove += OnMouseMove;
            element.MouseLeftButtonUp += OnMouseLeftButtonUp;
            element.MouseWheel += OnMouseWheel;
            element.DragOver += OnDragOver;
            element.Drop += OnDrop;
        }
        else
        {
            element.MouseLeftButtonDown -= OnMouseLeftButtonDown;
            element.MouseMove -= OnMouseMove;
            element.MouseLeftButtonUp -= OnMouseLeftButtonUp;
            element.MouseWheel -= OnMouseWheel;
            element.DragOver -= OnDragOver;
            element.Drop -= OnDrop;
        }
    }

    private static void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement surface || surface.DataContext is not CanvasViewModel viewModel)
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        var port = FindDataContext<PortViewModel>(source);

        if (port is not null)
        {
            viewModel.BeginConnection(port);
            surface.SetValue(IsConnectingProperty, true);
            surface.CaptureMouse();
            e.Handled = true;
            return;
        }

        var node = FindDataContext<NodeViewModel>(source);
        if (node is null)
        {
            viewModel.SelectedNode = null;
            return;
        }

        viewModel.SelectedNode = node;
        surface.SetValue(DragStateProperty, new DragState
        {
            Node = node,
            Start = e.GetPosition(surface),
            OriginX = node.X,
            OriginY = node.Y
        });
        surface.CaptureMouse();
        e.Handled = true;
    }

    private static void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement surface || surface.DataContext is not CanvasViewModel viewModel)
        {
            return;
        }

        if ((bool)surface.GetValue(IsConnectingProperty))
        {
            viewModel.UpdateConnection(e.GetPosition(surface));
            return;
        }

        if (surface.GetValue(DragStateProperty) is not DragState state || state.Node is null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag(surface, state);
            return;
        }

        var position = e.GetPosition(surface);
        var deltaX = position.X - state.Start.X;
        var deltaY = position.Y - state.Start.Y;

        if (!state.IsDragging && Math.Abs(deltaX) + Math.Abs(deltaY) < 3)
        {
            return;
        }

        if (!state.UndoPushed)
        {
            // 真正开始拖动时记录一次撤销快照，单纯点选不会污染撤销栈。
            viewModel.PushUndo();
            state.UndoPushed = true;
        }

        state.IsDragging = true;
        state.Node.X = Math.Max(0, state.OriginX + deltaX);
        state.Node.Y = Math.Max(0, state.OriginY + deltaY);
    }

    private static void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement surface || surface.DataContext is not CanvasViewModel viewModel)
        {
            return;
        }

        if ((bool)surface.GetValue(IsConnectingProperty))
        {
            var hit = surface.InputHitTest(e.GetPosition(surface)) as DependencyObject;
            var target = FindDataContext<PortViewModel>(hit);
            viewModel.EndConnection(target);
            surface.SetValue(IsConnectingProperty, false);
            surface.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (surface.GetValue(DragStateProperty) is DragState state)
        {
            EndDrag(surface, state);
        }
    }

    private static void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }

        if (sender is not FrameworkElement surface || surface.DataContext is not CanvasViewModel viewModel)
        {
            return;
        }

        viewModel.Zoom = viewModel.Zoom + (e.Delta > 0 ? 0.1 : -0.1);
        e.Handled = true;
    }

    private static void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(NodeTypeDescriptor)))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private static void OnDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement surface
            || surface.DataContext is not CanvasViewModel viewModel
            || e.Data.GetData(typeof(NodeTypeDescriptor)) is not NodeTypeDescriptor descriptor)
        {
            return;
        }

        viewModel.AddNode(descriptor, e.GetPosition(surface));
        e.Handled = true;
    }

    private static void EndDrag(FrameworkElement surface, DragState state)
    {
        surface.SetValue(DragStateProperty, null);
        surface.ReleaseMouseCapture();
    }

    private static T? FindDataContext<T>(DependencyObject? current) where T : class
    {
        while (current is not null)
        {
            if (current is FrameworkElement element && element.DataContext is T match)
            {
                return match;
            }

            if (current is FrameworkContentElement contentElement && contentElement.DataContext is T contentMatch)
            {
                return contentMatch;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }
}
