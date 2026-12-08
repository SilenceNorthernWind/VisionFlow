using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VisionFlow.UI.Views;

/// <summary>全屏图像查看器：滚轮缩放、拖动平移、双击切换 100%/适应窗口。</summary>
public partial class ImagePreviewWindow : Window
{
    private const double MinScale = 0.05;
    private const double MaxScale = 32.0;
    private const double ZoomStep = 1.2;

    private double _scale = 1.0;
    private double _fitScale = 1.0;
    private bool _isDragging;
    private Point _dragStart;
    private Point _dragOffset;

    public ImagePreviewWindow(ImageSource? source, string? title = null)
    {
        InitializeComponent();

        PreviewImage.Source = source;
        Title = string.IsNullOrWhiteSpace(title) ? "图像预览" : title;
        TitleText.Text = Title;

        if (source is BitmapSource bitmap)
        {
            ResolutionText.Text = $"{bitmap.PixelWidth} × {bitmap.PixelHeight} px";
        }
        else if (source is not null)
        {
            ResolutionText.Text = $"{source.Width:0} × {source.Height:0}";
        }
        else
        {
            ResolutionText.Text = "无图像";
        }

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Focus();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitToWindow));
    }

    private void FitToWindow()
    {
        if (PreviewImage.Source is not ImageSource source)
        {
            return;
        }

        var viewportWidth = Scroll.ViewportWidth;
        var viewportHeight = Scroll.ViewportHeight;
        if (viewportWidth <= 1 || viewportHeight <= 1)
        {
            viewportWidth = Math.Max(1, ActualWidth);
            viewportHeight = Math.Max(1, ActualHeight - 110);
        }

        var imageWidth = source.Width;
        var imageHeight = source.Height;
        if (imageWidth <= 0 || imageHeight <= 0)
        {
            return;
        }

        var availableWidth = Math.Max(80, viewportWidth - 96);
        var availableHeight = Math.Max(80, viewportHeight - 150);

        _fitScale = Math.Clamp(
            Math.Min(availableWidth / imageWidth, availableHeight / imageHeight),
            MinScale,
            MaxScale);

        // 小图不主动放大，避免模糊；需要时用滚轮或“100%”自行放大。
        _scale = Math.Min(_fitScale, 1.0);
        ApplyScale();
        Scroll.ScrollToHorizontalOffset(0);
        Scroll.ScrollToVerticalOffset(0);
    }

    private void ApplyScale()
    {
        PreviewImage.LayoutTransform = new ScaleTransform(_scale, _scale);
        ZoomText.Text = $"{_scale * 100:0}%";
    }

    private void ZoomAt(Point viewportAnchor, Point imageAnchor, double factor)
    {
        var oldScale = _scale;
        var newScale = Math.Clamp(oldScale * factor, MinScale, MaxScale);
        if (Math.Abs(newScale - oldScale) < 0.0001)
        {
            return;
        }

        _scale = newScale;
        ApplyScale();
        Scroll.UpdateLayout();

        // 让鼠标指向的图像像素在缩放后仍停留在原位置，避免“缩放跑偏”。
        var pointNow = PreviewImage.TranslatePoint(imageAnchor, Scroll);
        Scroll.ScrollToHorizontalOffset(Scroll.HorizontalOffset + (pointNow.X - viewportAnchor.X));
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + (pointNow.Y - viewportAnchor.Y));
    }

    private void ToggleZoom()
    {
        if (PreviewImage.Source is null)
        {
            return;
        }

        if (Math.Abs(_scale - _fitScale) < 0.01)
        {
            _scale = 1.0;
            ApplyScale();
        }
        else
        {
            FitToWindow();
        }
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (PreviewImage.Source is null)
        {
            return;
        }

        ZoomAt(e.GetPosition(Scroll), e.GetPosition(PreviewImage), e.Delta > 0 ? ZoomStep : 1 / ZoomStep);
        e.Handled = true;
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            ToggleZoom();
            return;
        }

        _isDragging = true;
        _dragStart = e.GetPosition(Scroll);
        _dragOffset = new Point(Scroll.HorizontalOffset, Scroll.VerticalOffset);
        Scroll.CaptureMouse();
        Scroll.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        var current = e.GetPosition(Scroll);
        Scroll.ScrollToHorizontalOffset(_dragOffset.X - (current.X - _dragStart.X));
        Scroll.ScrollToVerticalOffset(_dragOffset.Y - (current.Y - _dragStart.Y));
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        Scroll.ReleaseMouseCapture();
        Scroll.Cursor = Cursors.Arrow;
        e.Handled = true;
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e) => ZoomFromCenter(ZoomStep);

    private void OnZoomOutClick(object sender, RoutedEventArgs e) => ZoomFromCenter(1 / ZoomStep);

    private void ZoomFromCenter(double factor)
    {
        if (PreviewImage.Source is not ImageSource source)
        {
            return;
        }

        var viewportAnchor = new Point(Scroll.ViewportWidth / 2, Scroll.ViewportHeight / 2);
        var imageAnchor = new Point(source.Width / 2, source.Height / 2);
        ZoomAt(viewportAnchor, imageAnchor, factor);
    }

    private void OnFitClick(object sender, RoutedEventArgs e) => FitToWindow();

    private void OnActualSizeClick(object sender, RoutedEventArgs e)
    {
        _scale = 1.0;
        ApplyScale();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Add:
            case Key.OemPlus:
                OnZoomInClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Subtract:
            case Key.OemMinus:
                OnZoomOutClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.D0:
            case Key.NumPad0:
                FitToWindow();
                e.Handled = true;
                break;
            case Key.D1:
            case Key.NumPad1:
                _scale = 1.0;
                ApplyScale();
                e.Handled = true;
                break;
        }
    }
}
