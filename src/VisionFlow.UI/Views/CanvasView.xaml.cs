using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MaterialDesignThemes.Wpf;
using Prism.Events;
using Prism.Ioc;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Models;
using VisionFlow.Engine;
using VisionFlow.UI.Localization;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

public partial class CanvasView : UserControl
{
    private Point _contextMenuPosition = new(200, 200);
    private Point _selectionStart;
    private bool _isBoxSelecting;

    public CanvasView(CanvasViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        var menu = new ContextMenu();
        Surface.ContextMenu = menu;
        Surface.ContextMenuOpening += OnSurfaceContextMenuOpening;

        Surface.MouseLeftButtonDown += OnSurfaceMouseLeftButtonDown;
        Surface.MouseMove += OnSurfaceMouseMove;
        Surface.MouseLeftButtonUp += OnSurfaceMouseLeftButtonUp;
        Surface.LostMouseCapture += (_, _) => CancelBoxSelection();

        MouseDown += (_, _) => Focus();

        // UI 虚拟化：滚动、缩放、尺寸变化时重新计算可见节点集合。
        CanvasScroll.ScrollChanged += (_, _) => ScheduleViewportUpdate();
        CanvasScroll.SizeChanged += (_, _) => ScheduleViewportUpdate();
        Loaded += (_, _) => ScheduleViewportUpdate();
        viewModel.ViewportInvalidated += (_, _) => ScheduleViewportUpdate();
    }

    private void ScheduleViewportUpdate()
    {
        Dispatcher.BeginInvoke(new Action(UpdateViewport), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void UpdateViewport()
    {
        if (ViewModel is not { } viewModel) return;

        var zoom = Math.Max(0.01, viewModel.Zoom);
        var width = CanvasScroll.ViewportWidth / zoom;
        var height = CanvasScroll.ViewportHeight / zoom;

        if (width <= 0 || height <= 0)
        {
            viewModel.ShowAllNodes();
            return;
        }

        var x = CanvasScroll.HorizontalOffset / zoom;
        var y = CanvasScroll.VerticalOffset / zoom;
        viewModel.UpdateViewport(new Rect(x, y, width, height));
    }

    private CanvasViewModel? ViewModel => DataContext as CanvasViewModel;

    private void OnConnectionMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not ConnectionViewModel connection)
        {
            return;
        }

        ViewModel?.SelectConnection(connection);
        Focus();
        e.Handled = true;
    }

    private void OnDeleteConnectionMenuClick(object sender, RoutedEventArgs e)
    {
        var connection = (sender as FrameworkElement)?.DataContext as ConnectionViewModel;

        if (connection is null && sender is MenuItem menuItem
            && menuItem.Parent is ContextMenu menu
            && menu.PlacementTarget is FrameworkElement placementTarget
            && placementTarget.DataContext is ConnectionViewModel targetConnection)
        {
            connection = targetConnection;
        }

        if (connection is not null)
        {
            ViewModel?.DeleteConnectionCommand.Execute(connection);
        }

        e.Handled = true;
    }

    /// <summary>
    /// 在画布空白处右键弹出完整节点工具箱；点击菜单项等价于从工具箱拖出一个节点。
    /// </summary>
    private void OnSurfaceContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var dataContext = (e.OriginalSource as FrameworkElement)?.DataContext;
        if (dataContext is NodeViewModel or ConnectionViewModel)
        {
            // 节点和连线保留各自的交互，不在其上方弹出添加节点菜单。
            e.Handled = true;
            return;
        }

        _contextMenuPosition = Mouse.GetPosition(Surface);

        var menu = Surface.ContextMenu;
        if (menu is null)
        {
            return;
        }

        menu.Items.Clear();

        var registry = ResolveRegistry();
        if (registry is null)
        {
            var empty = new MenuItem { Header = Loc.T("canvas.menu.toolbox.unavailable"), IsEnabled = false };
            menu.Items.Add(empty);
            return;
        }

        menu.Items.Add(new MenuItem { Header = Loc.T("canvas.menu.toolbox"), IsEnabled = false });
        menu.Items.Add(new Separator());

        foreach (var category in registry.Types
                     .Where(t => !t.Hidden)
                     .GroupBy(t => t.Category)
                     .OrderBy(g => g.Key))
        {
            var categoryItem = new MenuItem { Header = category.Key };

            foreach (var descriptor in category.OrderBy(t => t.DisplayName))
            {
                var item = new MenuItem
                {
                    Header = descriptor.DisplayName,
                    Tag = descriptor,
                    ToolTip = string.IsNullOrWhiteSpace(descriptor.Description)
                        ? descriptor.TypeKey
                        : descriptor.Description
                };

                if (Enum.TryParse<PackIconKind>(descriptor.Icon, out var iconKind))
                {
                    item.Icon = new PackIcon { Kind = iconKind, Width = 15, Height = 15 };
                }

                item.Click += OnAddNodeMenuClick;
                categoryItem.Items.Add(item);
            }

            menu.Items.Add(categoryItem);
        }
    }

    private void OnAddNodeMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: NodeTypeDescriptor descriptor } || ViewModel is not { } viewModel)
        {
            return;
        }

        var node = viewModel.AddNode(descriptor, _contextMenuPosition);
        viewModel.SelectedNode = node;
        Focus();
        e.Handled = true;
    }

    private static IAlgorithmRegistry? ResolveRegistry()
        => Application.Current is App app ? app.Container.Resolve<IAlgorithmRegistry>() : null;

    /// <summary>在画布空白处按下左键，开始拖动矩形框选节点。</summary>
    private void OnSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ClickCount != 1)
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        if (FindDataContext<NodeViewModel>(source) is not null
            || FindDataContext<PortViewModel>(source) is not null
            || FindDataContext<ConnectionViewModel>(source) is not null)
        {
            return;
        }

        _selectionStart = e.GetPosition(Surface);
        _isBoxSelecting = true;
        SelectionBox.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBox, _selectionStart.X);
        Canvas.SetTop(SelectionBox, _selectionStart.Y);
        SelectionBox.Width = 0;
        SelectionBox.Height = 0;
        Surface.CaptureMouse();
        e.Handled = true;
    }

    private void OnSurfaceMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isBoxSelecting) return;

        var current = e.GetPosition(Surface);
        var rect = new Rect(_selectionStart, current);
        Canvas.SetLeft(SelectionBox, rect.X);
        Canvas.SetTop(SelectionBox, rect.Y);
        SelectionBox.Width = rect.Width;
        SelectionBox.Height = rect.Height;
    }

    private void OnSurfaceMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isBoxSelecting) return;

        var rect = new Rect(_selectionStart, e.GetPosition(Surface));
        CancelBoxSelection();
        e.Handled = true;

        if (ViewModel is not { } viewModel) return;

        if (rect.Width < 4 && rect.Height < 4)
        {
            // 空白处单击：清空选择。
            viewModel.SelectNodes(Array.Empty<NodeViewModel>());
            return;
        }

        var hits = viewModel.Nodes
            .Where(n => rect.IntersectsWith(new Rect(n.X, n.Y, NodeViewModel.NodeWidth, n.NodeHeight)))
            .ToList();

        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
        {
            hits = viewModel.SelectedNodes.Concat(hits).Distinct().ToList();
        }

        viewModel.SelectNodes(hits, hits.FirstOrDefault());
    }

    private void CancelBoxSelection()
    {
        if (!_isBoxSelecting && SelectionBox.Visibility != Visibility.Visible) return;

        _isBoxSelecting = false;
        SelectionBox.Visibility = Visibility.Collapsed;
        SelectionBox.Width = 0;
        SelectionBox.Height = 0;

        if (Surface.IsMouseCaptured)
        {
            Surface.ReleaseMouseCapture();
        }
    }

    private NodeViewModel? ResolveNodeFromMenu(object sender)
    {
        if (sender is FrameworkElement { DataContext: NodeViewModel direct })
        {
            return direct;
        }

        if (sender is MenuItem menuItem
            && menuItem.Parent is ContextMenu menu
            && menu.PlacementTarget is FrameworkElement target
            && target.DataContext is NodeViewModel placementNode)
        {
            return placementNode;
        }

        return null;
    }

    private void EnsureNodeSelected(NodeViewModel node)
    {
        if (!node.IsSelected)
        {
            ViewModel?.SelectNodes(new[] { node }, node);
        }
    }

    private void OnNodeMenuCopyClick(object sender, RoutedEventArgs e)
    {
        if (ResolveNodeFromMenu(sender) is { } node)
        {
            EnsureNodeSelected(node);
            ViewModel?.CopySelection();
        }

        Focus();
        e.Handled = true;
    }

    private void OnNodeMenuPasteClick(object sender, RoutedEventArgs e)
    {
        ViewModel?.Paste();
        Focus();
        e.Handled = true;
    }

    private void OnNodeMenuDeleteClick(object sender, RoutedEventArgs e)
    {
        if (ResolveNodeFromMenu(sender) is { } node)
        {
            EnsureNodeSelected(node);
            ViewModel?.DeleteSelectedCommand.Execute();
        }

        Focus();
        e.Handled = true;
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

            current = current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OnNodeMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement element || element.DataContext is not NodeViewModel node)
        {
            return;
        }

        e.Handled = true;

        if (string.Equals(node.TypeKey, "script.csharp", StringComparison.OrdinalIgnoreCase))
        {
            OpenScriptEditor(node, ViewModel?.GetCachedInputs(node));
            return;
        }

        if (string.Equals(node.TypeKey, "script.python", StringComparison.OrdinalIgnoreCase))
        {
            OpenPythonEditor(node, ViewModel?.GetCachedInputs(node));
            return;
        }

        if (string.Equals(node.TypeKey, "image.camera", StringComparison.OrdinalIgnoreCase))
        {
            OpenCameraPreview(node);
            return;
        }

        if (DepthViewerLauncher.IsSupported(node))
        {
            DepthViewerLauncher.Edit(node, Application.Current?.MainWindow);
            return;
        }

        if (ContourTemplateEditorLauncher.IsSupported(node))
        {
            ContourTemplateEditorLauncher.Edit(node, Application.Current?.MainWindow);
            return;
        }

        if (node.TypeKey is { } typeKey && IsCalibrationNode(typeKey))
        {
            var window = new MultiPointCalibrationWindow(node);
            var owner = Application.Current?.MainWindow;
            if (owner is not null && !ReferenceEquals(owner, window))
            {
                window.Owner = owner;
            }

            window.ShowDialog();
            return;
        }

        if (node.Type.SupportsSubWorkflow)
        {
            OpenSubWorkflowEditor(node);
            return;
        }

        if (RoiEditorLauncher.IsSupported(node))
        {
            RoiEditorLauncher.Edit(node, Application.Current?.MainWindow);
        }
    }

    private static bool IsCalibrationNode(string typeKey)
        => typeKey.Trim().ToLowerInvariant() is
            "vision.multipointcalibration" or "vision.scale" or "vision.handeye" or "vision.calibration";

    private static void OpenSubWorkflowEditor(NodeViewModel node)
    {
        if (Application.Current is not App app)
        {
            return;
        }

        var registry = app.Container.Resolve<IAlgorithmRegistry>();
        var engine = app.Container.Resolve<WorkflowEngine>();
        var events = app.Container.Resolve<IEventAggregator>();

        var window = new SubWorkflowEditorWindow(node, registry, engine, events);
        var owner = Application.Current.MainWindow;
        if (owner is not null && !ReferenceEquals(owner, window))
        {
            window.Owner = owner;
        }

        window.ShowDialog();
    }

    private static void OpenCameraPreview(NodeViewModel node)
    {
        var window = new CameraPreviewWindow(node);
        var owner = Application.Current?.MainWindow;
        if (owner is not null && !ReferenceEquals(owner, window))
        {
            window.Owner = owner;
        }

        window.Show();
    }

    private static void OpenPythonEditor(
        NodeViewModel node,
        IReadOnlyDictionary<string, object?>? inputs)
    {
        var script = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, "Script", StringComparison.OrdinalIgnoreCase));
        var pythonPath = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, "PythonPath", StringComparison.OrdinalIgnoreCase));
        var workingDirectory = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, "WorkingDirectory", StringComparison.OrdinalIgnoreCase));
        var packagePaths = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, "PackagePaths", StringComparison.OrdinalIgnoreCase));
        var timeout = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, "TimeoutMs", StringComparison.OrdinalIgnoreCase));

        var timeoutMs = int.TryParse(timeout?.Value, out var parsed) ? parsed : 60_000;

        var editor = new PythonEditorWindow(
            node.Name,
            script?.Value ?? string.Empty,
            pythonPath?.Value ?? "python",
            workingDirectory?.Value ?? string.Empty,
            timeoutMs,
            packagePaths?.Value ?? string.Empty,
            inputs);

        var owner = Application.Current?.MainWindow;
        if (owner is not null && !ReferenceEquals(owner, editor))
        {
            editor.Owner = owner;
        }

        if (editor.ShowDialog() != true)
        {
            return;
        }

        if (script is not null)
        {
            script.Value = editor.ScriptCode;
        }

        if (pythonPath is not null)
        {
            pythonPath.Value = editor.PythonPath;
        }

        if (workingDirectory is not null)
        {
            workingDirectory.Value = editor.WorkingDirectory;
        }

        if (packagePaths is not null)
        {
            packagePaths.Value = editor.PackagePaths;
        }

        if (timeout is not null)
        {
            timeout.Value = editor.TimeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static void OpenScriptEditor(
        NodeViewModel node,
        IReadOnlyDictionary<string, object?>? inputs)
    {
        var codeParameter = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, "Code", StringComparison.OrdinalIgnoreCase));
        var referencesParameter = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, "References", StringComparison.OrdinalIgnoreCase));

        var editor = new ScriptEditorWindow(
            node.Name,
            codeParameter?.Value ?? string.Empty,
            referencesParameter?.Value ?? string.Empty,
            inputs);

        var owner = Application.Current?.MainWindow;
        if (owner is not null && !ReferenceEquals(owner, editor))
        {
            editor.Owner = owner;
        }

        if (editor.ShowDialog() != true)
        {
            return;
        }

        if (codeParameter is not null)
        {
            codeParameter.Value = editor.ScriptCode;
        }

        if (referencesParameter is not null)
        {
            referencesParameter.Value = editor.References;
        }
    }
}
