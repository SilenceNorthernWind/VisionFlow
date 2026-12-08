using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using VisionFlow.UI.Controls;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

public partial class AnnotationView : UserControl
{
    private readonly AnnotationViewModel _viewModel;

    public AnnotationView(AnnotationViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Canvas.ViewChanged += OnViewChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Canvas.FitToView();
        UpdateViewStatus();
        _viewModel.RefreshSamCommand.Execute();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Canvas.ViewChanged -= OnViewChanged;
    }

    private void OnFitToView(object sender, RoutedEventArgs e) => Canvas.FitToView();

    private void OnZoomIn(object sender, RoutedEventArgs e) => Canvas.ZoomIn();

    private void OnZoomOut(object sender, RoutedEventArgs e) => Canvas.ZoomOut();

    private void OnCreateObjectRequested(object? sender, AnnotationCreateEventArgs e)
        => _viewModel.HandleCreateObject(e.Point);

    private void OnGeometryChanged(object? sender, EventArgs e)
        => _viewModel.HandleGeometryChanged();

    private void OnViewChanged(object? sender, EventArgs e) => UpdateViewStatus();

    private void UpdateViewStatus()
    {
        ZoomText.Text = $"{Canvas.Zoom * 100:0}%";
        CursorText.Text = Canvas.CursorImagePoint is { } point
            ? $"x {point.X:0}  y {point.Y:0}"
            : string.Empty;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ReferenceEquals(Keyboard.FocusedElement, SearchBox))
        {
            SearchBox.Text = string.Empty;
            e.Handled = true;
            return;
        }

        if (Keyboard.FocusedElement is TextBoxBase or ComboBox or ComboBoxItem) return;

        if (e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.Key == Key.S)
            {
                if (_viewModel.SaveProjectCommand.CanExecute()) _viewModel.SaveProjectCommand.Execute();
                e.Handled = true;
            }

            return;
        }

        switch (e.Key)
        {
            case Key.A:
                _viewModel.PreviousImageCommand.Execute();
                e.Handled = true;
                break;
            case Key.D:
                _viewModel.NextImageCommand.Execute();
                e.Handled = true;
                break;
            case Key.V:
                _viewModel.Tool = AnnotationTool.Select;
                e.Handled = true;
                break;
            case Key.B:
                _viewModel.Tool = AnnotationTool.Brush;
                e.Handled = true;
                break;
            case Key.E:
                _viewModel.Tool = AnnotationTool.Eraser;
                e.Handled = true;
                break;
            case Key.F:
                Canvas.FitToView();
                e.Handled = true;
                break;
            case Key.OemPlus:
            case Key.Add:
                Canvas.ZoomIn();
                e.Handled = true;
                break;
            case Key.OemMinus:
            case Key.Subtract:
                Canvas.ZoomOut();
                e.Handled = true;
                break;
            case Key.Delete:
                if (_viewModel.DeleteObjectCommand.CanExecute())
                {
                    _viewModel.DeleteObjectCommand.Execute();
                    e.Handled = true;
                }

                break;
        }
    }
}
