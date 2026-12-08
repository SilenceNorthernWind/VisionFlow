using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using VisionFlow.Algorithms.Imaging;

namespace VisionFlow.UI.Views;

/// <summary>
/// 图像 ROI 编辑器：支持矩形、多边形、圆形三种形状。
/// 矩形拖拽绘制，圆形从圆心拖出半径，多边形连续点击顶点、双击或右键闭合。
/// 返回的坐标是原图像素坐标，由调用方写回节点参数。
/// </summary>
public partial class RoiEditorWindow : Window
{
    private readonly int _imageWidth;
    private readonly int _imageHeight;
    private readonly bool _hasImage;

    private bool _ready;
    private bool _suppressShapeChange;
    private bool _suppressSlider;
    private bool _dragging;
    private bool _polygonClosed;

    private RoiShape _shape;
    private System.Windows.Rect _bounds;
    private readonly List<System.Windows.Point> _points = new();

    private System.Windows.Point _dragStart;
    private System.Windows.Point _circleCenter;
    private double _circleRadius;
    private readonly PoseOffset? _previewPose;

    private string? _activeHandle;
    private System.Windows.Rect _handleStartBounds;

    public RoiEditorWindow(
        BitmapSource? image,
        int x,
        int y,
        int width,
        int height,
        bool enabled,
        string? shape = null,
        string? points = null,
        int centerX = 0,
        int centerY = 0,
        int radius = 0,
        PoseOffset? previewPose = null,
        bool followPositionCorrection = true)
    {
        InitializeComponent();

        _shape = RoiSupport.ParseShape(shape);
        _previewPose = previewPose;
        RoiEnabled = enabled;
        FollowPoseCheckBox.IsChecked = followPositionCorrection;

        if (image is not null)
        {
            _hasImage = true;
            _imageWidth = image.PixelWidth;
            _imageHeight = image.PixelHeight;

            PreviewImage.Source = image;
            ImageHost.Width = Math.Max(1, _imageWidth);
            ImageHost.Height = Math.Max(1, _imageHeight);
            NoImageText.Visibility = Visibility.Collapsed;
        }
        else
        {
            _hasImage = false;
            ImageHost.Width = 640;
            ImageHost.Height = 480;
            PreviewImage.Visibility = Visibility.Collapsed;
            Overlay.Cursor = Cursors.Arrow;
            NoImageText.Visibility = Visibility.Visible;
            _shape = RoiShape.Rectangle;
        }

        var initial = Normalize(new System.Windows.Rect(x, y, width, height));
        if (!_hasImage)
        {
            initial = initial.Width > 0 && initial.Height > 0 ? initial : new System.Windows.Rect(0, 0, 0, 0);
        }

        switch (_shape)
        {
            case RoiShape.Circle when radius > 0:
                _circleCenter = ClampPoint(new System.Windows.Point(centerX, centerY));
                _circleRadius = _hasImage
                    ? Math.Min(radius, Math.Max(_imageWidth, _imageHeight))
                    : radius;
                _bounds = CircleBounds();
                break;

            case RoiShape.Polygon:
            {
                var parsed = RoiSupport.ParsePoints(points)
                    .Select(p => ClampPoint(new System.Windows.Point(p.X, p.Y)))
                    .ToList();
                if (parsed.Count >= 3)
                {
                    _points.AddRange(parsed);
                    _bounds = BoundsOfPoints();
                    _polygonClosed = true;
                }
                else
                {
                    _bounds = EnsureInitialRect(initial);
                    SetPolygonFromBounds();
                }

                break;
            }

            default:
                _shape = RoiShape.Rectangle;
                _bounds = EnsureInitialRect(initial);
                break;
        }

        if (_shape == RoiShape.Circle)
        {
            if (_circleRadius <= 0 && _bounds.Width > 0 && _bounds.Height > 0)
            {
                _circleCenter = new System.Windows.Point(_bounds.X + _bounds.Width / 2d, _bounds.Y + _bounds.Height / 2d);
                _circleRadius = Math.Max(1, Math.Min(_bounds.Width, _bounds.Height) / 2d);
                _bounds = CircleBounds();
            }
        }

        _ready = true;
        SyncShapeRadios();
        ConfigureSliders();
        WriteTextBoxes(_bounds);
        RefreshVisual();
    }

    public int RoiX { get; private set; }

    public int RoiY { get; private set; }

    public int RoiWidth { get; private set; }

    public int RoiHeight { get; private set; }

    public bool RoiEnabled { get; private set; }

    public bool FollowPositionCorrection { get; private set; } = true;

    public string RoiShapeText { get; private set; } = RoiSupport.RectangleShape;

    public string RoiPointsText { get; private set; } = string.Empty;

    public int RoiCenterX { get; private set; }

    public int RoiCenterY { get; private set; }

    public int RoiRadius { get; private set; }

    private void OnFollowPoseChanged(object sender, RoutedEventArgs e)
    {
        if (_ready)
        {
            RefreshVisual();
        }
    }

    private void OnShapeChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressShapeChange)
        {
            return;
        }

        var shape = ReferenceEquals(sender, PolygonShapeRadio)
            ? RoiShape.Polygon
            : ReferenceEquals(sender, CircleShapeRadio)
                ? RoiShape.Circle
                : RoiShape.Rectangle;

        if (shape == _shape)
        {
            return;
        }

        SwitchShape(shape);
    }

    private void SwitchShape(RoiShape shape)
    {
        var bounds = _bounds;
        if (bounds.Width < 1 || bounds.Height < 1)
        {
            bounds = EnsureInitialRect(bounds);
        }

        _shape = shape;
        _dragging = false;
        _polygonClosed = false;
        ClosePolygonButton.Visibility = Visibility.Collapsed;
        PolygonPreview.Visibility = Visibility.Collapsed;

        switch (shape)
        {
            case RoiShape.Circle:
                _circleCenter = new System.Windows.Point(bounds.X + bounds.Width / 2d, bounds.Y + bounds.Height / 2d);
                _circleRadius = Math.Max(1, Math.Min(bounds.Width, bounds.Height) / 2d);
                _bounds = CircleBounds();
                break;

            case RoiShape.Polygon:
                _bounds = bounds;
                SetPolygonFromBounds();
                _polygonClosed = true;
                break;

            default:
                _bounds = bounds;
                _points.Clear();
                break;
        }

        WriteTextBoxes(_bounds);
        RefreshVisual();
    }

    private void OnOverlayMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_hasImage)
        {
            return;
        }

        var position = ClampPoint(e.GetPosition(Overlay));

        if (_shape == RoiShape.Polygon)
        {
            if (e.ClickCount >= 2)
            {
                // 双击时第一次点击已经落下一个顶点，先去掉重复点再闭合。
                if (_points.Count > 0 && Distance(_points[^1], position) <= 3)
                {
                    _points.RemoveAt(_points.Count - 1);
                }

                ClosePolygon();
                e.Handled = true;
                return;
            }

            if (_polygonClosed || _points.Count == 0)
            {
                _points.Clear();
                _polygonClosed = false;
            }

            if (_points.Count >= 3 && Distance(_points[0], position) <= 8)
            {
                ClosePolygon();
                e.Handled = true;
                return;
            }

            if (_points.Count == 0 || Distance(_points[^1], position) > 1)
            {
                _points.Add(position);
            }

            _bounds = BoundsOfPoints();
            WriteTextBoxes(_bounds);
            RefreshVisual();
            e.Handled = true;
            return;
        }

        _dragStart = position;
        _dragging = true;
        Overlay.CaptureMouse();

        if (_shape == RoiShape.Circle)
        {
            _circleCenter = position;
            _circleRadius = 0;
            _bounds = new System.Windows.Rect(position, position);
        }
        else
        {
            _bounds = new System.Windows.Rect(position, position);
        }

        RefreshVisual();
        e.Handled = true;
    }

    private void OnHandleMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_hasImage || sender is not FrameworkElement element || element.Tag is not string tag)
        {
            return;
        }

        _activeHandle = tag;
        _dragging = false;
        _handleStartBounds = _bounds;
        Overlay.CaptureMouse();
        e.Handled = true;
    }

    private void DragHandle(System.Windows.Point position)
    {
        var tag = _activeHandle;
        if (string.IsNullOrWhiteSpace(tag))
        {
            return;
        }

        if (tag.StartsWith("polygon:", StringComparison.Ordinal)
            && int.TryParse(tag.AsSpan("polygon:".Length), out var index)
            && index >= 0 && index < _points.Count)
        {
            _points[index] = position;
            _bounds = BoundsOfPoints();
        }
        else if (tag == "circle:center")
        {
            _circleCenter = position;
            _bounds = CircleBounds();
        }
        else if (tag == "circle:radius")
        {
            _circleRadius = Math.Max(1, Distance(_circleCenter, position));
            _bounds = CircleBounds();
        }
        else if (tag.StartsWith("rect:", StringComparison.Ordinal)
                 && int.TryParse(tag.AsSpan("rect:".Length), out var corner))
        {
            var left = _handleStartBounds.Left;
            var top = _handleStartBounds.Top;
            var right = _handleStartBounds.Right;
            var bottom = _handleStartBounds.Bottom;

            switch (corner)
            {
                case 0: left = position.X; top = position.Y; break;
                case 1: top = position.Y; break;
                case 2: right = position.X; top = position.Y; break;
                case 3: right = position.X; break;
                case 4: right = position.X; bottom = position.Y; break;
                case 5: bottom = position.Y; break;
                case 6: left = position.X; bottom = position.Y; break;
                case 7: left = position.X; break;
            }

            _bounds = Normalize(new System.Windows.Rect(
                new System.Windows.Point(left, top),
                new System.Windows.Point(right, bottom)));
        }

        WriteTextBoxes(_bounds);
        RefreshVisual();
    }

    private void OnOverlayMouseMove(object sender, MouseEventArgs e)
    {
        if (!_hasImage)
        {
            return;
        }

        var position = ClampPoint(e.GetPosition(Overlay));

        if (_activeHandle is not null)
        {
            DragHandle(position);
            e.Handled = true;
            return;
        }

        if (_dragging)
        {
            if (_shape == RoiShape.Circle)
            {
                _circleRadius = Distance(_circleCenter, position);
                _bounds = CircleBounds();
            }
            else
            {
                _bounds = Normalize(new System.Windows.Rect(_dragStart, position));
            }

            WriteTextBoxes(_bounds);
            RefreshVisual();
            e.Handled = true;
            return;
        }

        if (_shape == RoiShape.Polygon && _points.Count > 0 && !_polygonClosed)
        {
            var last = _points[^1];
            PolygonPreview.X1 = last.X;
            PolygonPreview.Y1 = last.Y;
            PolygonPreview.X2 = position.X;
            PolygonPreview.Y2 = position.Y;
            PolygonPreview.Visibility = Visibility.Visible;
        }
    }

    private void OnOverlayMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_activeHandle is not null)
        {
            _activeHandle = null;
            Overlay.ReleaseMouseCapture();

            if (_shape == RoiShape.Circle)
            {
                _circleRadius = Math.Max(1, _circleRadius);
                _bounds = CircleBounds();
            }

            if (_bounds.Width < 1 || _bounds.Height < 1)
            {
                _bounds = EnsureInitialRect(_bounds);
            }

            WriteTextBoxes(_bounds);
            RefreshVisual();
            e.Handled = true;
            return;
        }

        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        Overlay.ReleaseMouseCapture();

        if (_shape == RoiShape.Circle)
        {
            _circleRadius = Math.Max(1, _circleRadius);
            _bounds = CircleBounds();
        }

        if (_bounds.Width < 1 || _bounds.Height < 1)
        {
            _bounds = EnsureInitialRect(_bounds);
        }

        WriteTextBoxes(_bounds);
        RefreshVisual();
        e.Handled = true;
    }

    private void OnOverlayMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_shape == RoiShape.Polygon && _points.Count >= 3 && !_polygonClosed)
        {
            ClosePolygon();
            e.Handled = true;
        }
    }

    private void OnClosePolygonClick(object sender, RoutedEventArgs e) => ClosePolygon();

    private void ClosePolygon()
    {
        if (_points.Count < 3)
        {
            return;
        }

        _polygonClosed = true;
        PolygonPreview.Visibility = Visibility.Collapsed;
        _bounds = BoundsOfPoints();
        WriteTextBoxes(_bounds);
        RefreshVisual();
    }

    private void OnFullImageClick(object sender, RoutedEventArgs e)
    {
        if (!_hasImage)
        {
            return;
        }

        _bounds = new System.Windows.Rect(0, 0, _imageWidth, _imageHeight);
        _points.Clear();
        _polygonClosed = false;

        if (_shape == RoiShape.Polygon)
        {
            SetPolygonFromBounds();
            _polygonClosed = true;
        }
        else if (_shape == RoiShape.Circle)
        {
            _circleCenter = new System.Windows.Point(_imageWidth / 2d, _imageHeight / 2d);
            _circleRadius = Math.Max(1, Math.Min(_imageWidth, _imageHeight) / 2d);
            _bounds = CircleBounds();
        }

        WriteTextBoxes(_bounds);
        RefreshVisual();
        RoiEnabled = true;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        RoiEnabled = false;
        RoiShapeText = RoiSupport.ToShapeText(_shape);
        RoiPointsText = _shape == RoiShape.Polygon && _points.Count >= 3
            ? string.Join(";", _points.Select(p =>
                $"{((int)Math.Round(p.X)).ToString(CultureInfo.InvariantCulture)},{((int)Math.Round(p.Y)).ToString(CultureInfo.InvariantCulture)}"))
            : string.Empty;
        RoiCenterX = (int)Math.Round(_circleCenter.X);
        RoiCenterY = (int)Math.Round(_circleCenter.Y);
        RoiRadius = (int)Math.Round(_circleRadius);
        FollowPositionCorrection = FollowPoseCheckBox.IsChecked == true;
        DialogResult = true;
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        FollowPositionCorrection = FollowPoseCheckBox.IsChecked == true;
        var x = (int)Math.Round(XSlider.Value);
        var y = (int)Math.Round(YSlider.Value);
        var width = (int)Math.Round(WSlider.Value);
        var height = (int)Math.Round(HSlider.Value);

        var rect = Normalize(new System.Windows.Rect(x, y, width, height));
        if (_hasImage)
        {
            rect = ClampToImage(rect);
        }

        if (rect.Width < 1 || rect.Height < 1)
        {
            RoiEnabled = false;
            RoiX = 0;
            RoiY = 0;
            RoiWidth = 0;
            RoiHeight = 0;
            RoiShapeText = RoiSupport.ToShapeText(_shape);
            RoiPointsText = string.Empty;
            RoiCenterX = 0;
            RoiCenterY = 0;
            RoiRadius = 0;
            DialogResult = true;
            return;
        }

        switch (_shape)
        {
            case RoiShape.Polygon:
                ScalePolygonTo(rect);
                RoiShapeText = RoiSupport.PolygonShape;
                RoiPointsText = string.Join(";", _points.Select(p =>
                    $"{((int)Math.Round(p.X)).ToString(CultureInfo.InvariantCulture)},{((int)Math.Round(p.Y)).ToString(CultureInfo.InvariantCulture)}"));
                break;

            case RoiShape.Circle:
                _circleCenter = new System.Windows.Point(rect.X + rect.Width / 2d, rect.Y + rect.Height / 2d);
                _circleRadius = Math.Max(1, Math.Min(rect.Width, rect.Height) / 2d);
                if (_hasImage)
                {
                    _circleCenter = ClampPoint(_circleCenter);
                }

                RoiShapeText = RoiSupport.CircleShape;
                RoiPointsText = string.Empty;
                break;

            default:
                RoiShapeText = RoiSupport.RectangleShape;
                RoiPointsText = string.Empty;
                break;
        }

        RoiX = (int)Math.Round(rect.X);
        RoiY = (int)Math.Round(rect.Y);
        RoiWidth = (int)Math.Round(rect.Width);
        RoiHeight = (int)Math.Round(rect.Height);
        RoiCenterX = (int)Math.Round(_circleCenter.X);
        RoiCenterY = (int)Math.Round(_circleCenter.Y);
        RoiRadius = (int)Math.Round(_circleRadius);
        RoiEnabled = true;

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void SyncShapeRadios()
    {
        _suppressShapeChange = true;
        RectShapeRadio.IsChecked = _shape == RoiShape.Rectangle;
        PolygonShapeRadio.IsChecked = _shape == RoiShape.Polygon;
        CircleShapeRadio.IsChecked = _shape == RoiShape.Circle;
        _suppressShapeChange = false;
    }

    private void RefreshVisual()
    {
        RoiRect.Visibility = Visibility.Collapsed;
        RoiPolygon.Visibility = Visibility.Collapsed;
        RoiEllipse.Visibility = Visibility.Collapsed;
        GhostRect.Visibility = Visibility.Collapsed;
        GhostPolygon.Visibility = Visibility.Collapsed;
        GhostEllipse.Visibility = Visibility.Collapsed;
        Vertices.Children.Clear();

        ShapeHintText.Text = _shape switch
        {
            RoiShape.Polygon => _polygonClosed
                ? "多边形已闭合，可切换形状重新绘制。"
                : "连续点击添加顶点，双击、右键或点“闭合多边形”完成。",
            RoiShape.Circle => "按住左键从圆心拖出半径。",
            _ => "按住左键拖动画出矩形。"
        };

        switch (_shape)
        {
            case RoiShape.Polygon:
                DrawPolygon();
                break;

            case RoiShape.Circle:
                DrawCircle();
                break;

            default:
                DrawRect();
                break;
        }

        ClosePolygonButton.Visibility = _shape == RoiShape.Polygon && _points.Count >= 3 && !_polygonClosed
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_shape != RoiShape.Polygon || _polygonClosed)
        {
            PolygonPreview.Visibility = Visibility.Collapsed;
        }

        DrawGhost();

        SizeText.Text = _shape switch
        {
            RoiShape.Polygon => _hasImage
                ? $"{_imageWidth} × {_imageHeight} px · 多边形 {_points.Count} 点"
                : $"无图像 · 多边形 {_points.Count} 点",
            RoiShape.Circle => _hasImage
                ? $"{_imageWidth} × {_imageHeight} px · 半径 {_circleRadius:0.#}"
                : $"无图像 · 半径 {_circleRadius:0.#}",
            _ => _hasImage ? $"{_imageWidth} × {_imageHeight} px" : "无图像"
        };
    }

    private void DrawRect()
    {
        if (_bounds.Width < 1 || _bounds.Height < 1)
        {
            return;
        }

        Canvas.SetLeft(RoiRect, _bounds.X);
        Canvas.SetTop(RoiRect, _bounds.Y);
        RoiRect.Width = _bounds.Width;
        RoiRect.Height = _bounds.Height;
        RoiRect.Visibility = Visibility.Visible;

        // 四角 + 四边中点共 8 个拖拽手柄。
        var cx = _bounds.X + _bounds.Width / 2d;
        var cy = _bounds.Y + _bounds.Height / 2d;
        AddHandle(new System.Windows.Point(_bounds.Left, _bounds.Top), "rect:0");
        AddHandle(new System.Windows.Point(cx, _bounds.Top), "rect:1");
        AddHandle(new System.Windows.Point(_bounds.Right, _bounds.Top), "rect:2");
        AddHandle(new System.Windows.Point(_bounds.Right, cy), "rect:3");
        AddHandle(new System.Windows.Point(_bounds.Right, _bounds.Bottom), "rect:4");
        AddHandle(new System.Windows.Point(cx, _bounds.Bottom), "rect:5");
        AddHandle(new System.Windows.Point(_bounds.Left, _bounds.Bottom), "rect:6");
        AddHandle(new System.Windows.Point(_bounds.Left, cy), "rect:7");
    }

    private void DrawPolygon()
    {
        if (_points.Count == 0)
        {
            return;
        }

        for (var i = 0; i < _points.Count; i++)
        {
            AddHandle(_points[i], $"polygon:{i}");
        }

        if (_points.Count < 3)
        {
            return;
        }

        RoiPolygon.Points = new PointCollection(_points);
        RoiPolygon.Visibility = Visibility.Visible;
    }

    private void DrawCircle()
    {
        if (_circleRadius < 1)
        {
            return;
        }

        Canvas.SetLeft(RoiEllipse, _circleCenter.X - _circleRadius);
        Canvas.SetTop(RoiEllipse, _circleCenter.Y - _circleRadius);
        RoiEllipse.Width = _circleRadius * 2;
        RoiEllipse.Height = _circleRadius * 2;
        RoiEllipse.Visibility = Visibility.Visible;

        AddHandle(_circleCenter, "circle:center");
        AddHandle(new System.Windows.Point(_circleCenter.X + _circleRadius, _circleCenter.Y), "circle:radius");
    }

    private void AddHandle(System.Windows.Point point, string tag, Brush? fill = null)
    {
        var handle = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = fill ?? (TryFindResource("AccentBrush") as Brush ?? Brushes.DeepSkyBlue),
            Stroke = Brushes.White,
            StrokeThickness = 1,
            Cursor = Cursors.SizeAll,
            Tag = tag,
            ToolTip = "拖动调整 ROI"
        };

        handle.MouseLeftButtonDown += OnHandleMouseLeftButtonDown;
        Canvas.SetLeft(handle, point.X - 5);
        Canvas.SetTop(handle, point.Y - 5);
        Vertices.Children.Add(handle);
    }

    /// <summary>绘制上游位置修正后的 ROI 虚线预览；实际保存的仍是未变换的原始 ROI。</summary>
    private void DrawGhost()
    {
        if (_previewPose is null || _previewPose.IsIdentity || !_hasImage
            || FollowPoseCheckBox.IsChecked != true)
        {
            return;
        }

        var centerX = _shape == RoiShape.Circle ? _circleCenter.X : _bounds.X + _bounds.Width / 2d;
        var centerY = _shape == RoiShape.Circle ? _circleCenter.Y : _bounds.Y + _bounds.Height / 2d;
        var pose = _previewPose.WithReference(centerX, centerY);

        switch (_shape)
        {
            case RoiShape.Circle:
            {
                var transformed = pose.Transform(
                    new OpenCvSharp.Point((int)Math.Round(_circleCenter.X), (int)Math.Round(_circleCenter.Y)),
                    _imageWidth, _imageHeight);
                var center = new System.Windows.Point(transformed.X, transformed.Y);
                var radius = Math.Max(1, _circleRadius * Math.Abs(_previewPose.Scale));
                Canvas.SetLeft(GhostEllipse, center.X - radius);
                Canvas.SetTop(GhostEllipse, center.Y - radius);
                GhostEllipse.Width = radius * 2;
                GhostEllipse.Height = radius * 2;
                GhostEllipse.Visibility = Visibility.Visible;
                break;
            }

            case RoiShape.Polygon when _points.Count >= 3:
            {
                var points = _points
                    .Select(p => pose.Transform(
                        new OpenCvSharp.Point((int)Math.Round(p.X), (int)Math.Round(p.Y)),
                        _imageWidth, _imageHeight))
                    .Select(p => new System.Windows.Point(p.X, p.Y))
                    .ToList();
                GhostPolygon.Points = new PointCollection(points);
                GhostPolygon.Visibility = Visibility.Visible;
                break;
            }

            default:
            {
                var rect = pose.Transform(
                    new OpenCvSharp.Rect((int)Math.Round(_bounds.X), (int)Math.Round(_bounds.Y),
                        (int)Math.Round(_bounds.Width), (int)Math.Round(_bounds.Height)),
                    _imageWidth, _imageHeight);
                Canvas.SetLeft(GhostRect, rect.X);
                Canvas.SetTop(GhostRect, rect.Y);
                GhostRect.Width = rect.Width;
                GhostRect.Height = rect.Height;
                GhostRect.Visibility = Visibility.Visible;
                break;
            }
        }
    }

    private void SetPolygonFromBounds()
    {
        _points.Clear();
        if (_bounds.Width < 1 || _bounds.Height < 1)
        {
            return;
        }

        _points.Add(new System.Windows.Point(_bounds.X, _bounds.Y));
        _points.Add(new System.Windows.Point(_bounds.Right, _bounds.Y));
        _points.Add(new System.Windows.Point(_bounds.Right, _bounds.Bottom));
        _points.Add(new System.Windows.Point(_bounds.X, _bounds.Bottom));
    }

    private void ScalePolygonTo(System.Windows.Rect target)
    {
        if (_points.Count < 3)
        {
            _bounds = target;
            SetPolygonFromBounds();
            return;
        }

        var source = _bounds;
        if (source.Width < 1 || source.Height < 1)
        {
            _bounds = target;
            SetPolygonFromBounds();
            return;
        }

        var scaleX = target.Width / source.Width;
        var scaleY = target.Height / source.Height;

        for (var i = 0; i < _points.Count; i++)
        {
            var point = _points[i];
            _points[i] = ClampPoint(new System.Windows.Point(
                target.X + (point.X - source.X) * scaleX,
                target.Y + (point.Y - source.Y) * scaleY));
        }

        _bounds = target;
    }

    private System.Windows.Rect BoundsOfPoints()
    {
        if (_points.Count == 0)
        {
            return _bounds;
        }

        var left = _points.Min(p => p.X);
        var top = _points.Min(p => p.Y);
        var right = _points.Max(p => p.X);
        var bottom = _points.Max(p => p.Y);
        return new System.Windows.Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private System.Windows.Rect CircleBounds()
    {
        var r = Math.Max(0, _circleRadius);
        return new System.Windows.Rect(_circleCenter.X - r, _circleCenter.Y - r, r * 2, r * 2);
    }

    private System.Windows.Rect EnsureInitialRect(System.Windows.Rect rect)
    {
        if (rect.Width >= 1 && rect.Height >= 1)
        {
            return ClampToImage(rect);
        }

        return _hasImage
            ? new System.Windows.Rect(0, 0, _imageWidth, _imageHeight)
            : new System.Windows.Rect(0, 0, 0, 0);
    }

    private void ConfigureSliders()
    {
        var maxX = _hasImage ? Math.Max(1, _imageWidth - 1) : 4096;
        var maxY = _hasImage ? Math.Max(1, _imageHeight - 1) : 4096;
        var maxW = _hasImage ? Math.Max(1, _imageWidth) : 4096;
        var maxH = _hasImage ? Math.Max(1, _imageHeight) : 4096;

        XSlider.Maximum = maxX;
        YSlider.Maximum = maxY;
        WSlider.Maximum = maxW;
        HSlider.Maximum = maxH;
    }

    /// <summary>用滑动栏同步 ROI 数值，替代原先的 X/Y/宽/高 文本框。</summary>
    private void WriteTextBoxes(System.Windows.Rect rect)
    {
        _suppressSlider = true;
        XSlider.Value = Math.Clamp(rect.X, XSlider.Minimum, XSlider.Maximum);
        YSlider.Value = Math.Clamp(rect.Y, YSlider.Minimum, YSlider.Maximum);
        WSlider.Value = Math.Clamp(rect.Width, WSlider.Minimum, WSlider.Maximum);
        HSlider.Value = Math.Clamp(rect.Height, HSlider.Minimum, HSlider.Maximum);
        _suppressSlider = false;
    }

    private void OnSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _suppressSlider)
        {
            return;
        }

        var rect = Normalize(new System.Windows.Rect(
            XSlider.Value,
            YSlider.Value,
            WSlider.Value,
            HSlider.Value));

        if (_hasImage)
        {
            rect = ClampToImage(rect);
        }

        switch (_shape)
        {
            case RoiShape.Circle:
                _circleCenter = new System.Windows.Point(rect.X + rect.Width / 2d, rect.Y + rect.Height / 2d);
                _circleRadius = Math.Max(1, Math.Min(rect.Width, rect.Height) / 2d);
                _bounds = CircleBounds();
                break;

            case RoiShape.Polygon:
                _polygonClosed = _points.Count >= 3;
                ScalePolygonTo(rect);
                break;

            default:
                _bounds = rect;
                break;
        }

        WriteTextBoxes(_bounds);
        RefreshVisual();
    }

    private static System.Windows.Rect Normalize(System.Windows.Rect rect)
    {
        var x1 = rect.X;
        var y1 = rect.Y;
        var x2 = rect.X + rect.Width;
        var y2 = rect.Y + rect.Height;

        var left = Math.Min(x1, x2);
        var top = Math.Min(y1, y2);
        var width = Math.Abs(x2 - x1);
        var height = Math.Abs(y2 - y1);
        return new System.Windows.Rect(left, top, width, height);
    }

    private System.Windows.Rect ClampToImage(System.Windows.Rect rect)
    {
        if (!_hasImage)
        {
            return rect;
        }

        var left = Math.Clamp(rect.X, 0, Math.Max(0, _imageWidth - 1));
        var top = Math.Clamp(rect.Y, 0, Math.Max(0, _imageHeight - 1));
        var right = Math.Clamp(rect.X + rect.Width, 0, _imageWidth);
        var bottom = Math.Clamp(rect.Y + rect.Height, 0, _imageHeight);
        return new System.Windows.Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private System.Windows.Point ClampPoint(System.Windows.Point point)
    {
        if (!_hasImage)
        {
            return point;
        }

        return new System.Windows.Point(
            Math.Clamp(point.X, 0, Math.Max(0, _imageWidth - 1)),
            Math.Clamp(point.Y, 0, Math.Max(0, _imageHeight - 1)));
    }

    private static double Distance(System.Windows.Point a, System.Windows.Point b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static int ParseInt(string? text, int fallback)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
}
