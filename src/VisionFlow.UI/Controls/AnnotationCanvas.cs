using System.Collections;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VisionFlow.Algorithms.Annotation;

namespace VisionFlow.UI.Controls;

public enum AnnotationTool
{
    Select,
    Brush,
    Eraser
}

public sealed class AnnotationCreateEventArgs : EventArgs
{
    public AnnotationCreateEventArgs(AnnotationPoint point) => Point = point;

    public AnnotationPoint Point { get; }
}

/// <summary>选中手动框后显示在包围盒上的八个缩放控制点。</summary>
public enum AnnotationResizeHandle
{
    NorthWest,
    North,
    NorthEast,
    East,
    SouthEast,
    South,
    SouthWest,
    West
}

/// <summary>
/// 标注画布：缩放、平移、目标点选、多边形叠加，以及笔刷 / 橡皮擦精修。
/// 只在交互结束时重建受影响目标的多边形，并显式通知界面重绘，避免整幅图频繁重算。
/// </summary>
public sealed class AnnotationCanvas : FrameworkElement
{
    public static readonly DependencyProperty ImageSourceProperty = DependencyProperty.Register(
        nameof(ImageSource),
        typeof(ImageSource),
        typeof(AnnotationCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnImageChanged));

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(IEnumerable),
        typeof(AnnotationCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnItemsChanged));

    public static readonly DependencyProperty SelectedObjectProperty = DependencyProperty.Register(
        nameof(SelectedObject),
        typeof(AnnotationObject),
        typeof(AnnotationCanvas),
        new FrameworkPropertyMetadata(null,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty ToolProperty = DependencyProperty.Register(
        nameof(Tool),
        typeof(AnnotationTool),
        typeof(AnnotationCanvas),
        new FrameworkPropertyMetadata(AnnotationTool.Select, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BrushSizeProperty = DependencyProperty.Register(
        nameof(BrushSize),
        typeof(double),
        typeof(AnnotationCanvas),
        new FrameworkPropertyMetadata(24d, FrameworkPropertyMetadataOptions.AffectsRender, null, CoerceBrushSize));

    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom),
        typeof(double),
        typeof(AnnotationCanvas),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush BackdropBrush = FreezeBrush(Color.FromRgb(0x15, 0x1C, 0x21));
    private static readonly Brush ShadowBrush = FreezeBrush(Color.FromArgb(0x60, 0, 0, 0));
    private static readonly Brush LabelBrush = FreezeBrush(Color.FromArgb(0xCC, 0x10, 0x16, 0x1B));
    private static readonly Brush WhiteBrush = FreezeBrush(Colors.White);
    private static readonly Brush EraseBrush = FreezeBrush(Color.FromArgb(0xCC, 0xEF, 0x53, 0x50));
    private static readonly Brush[] ClassBrushes = BuildPalette();
    private static readonly Pen BoundsPen = FreezePen(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF), 1, DashStyles.Dash);
    private static readonly Brush HandleBrush = FreezeBrush(Colors.White);
    private static readonly Pen HandlePen = FreezePen(Color.FromRgb(0x0E, 0x14, 0x18), 1.2);
    private static readonly Pen HandleActivePen = FreezePen(Color.FromRgb(0x5B, 0xD8, 0xE8), 1.6);
    private static readonly Typeface LabelTypeface = new("Segoe UI");

    private const double HandleHalfSize = 4.2;
    private const double HandleHitRadius = 7.5;

    private double _zoom = 1;
    private Vector _offset;
    private bool _fitted;
    private bool _isPanning;
    private Point _lastPanPoint;
    private bool _isStroking;
    private AnnotationObject? _strokeTarget;
    private readonly List<AnnotationPoint> _strokePoints = new();
    private bool _strokeErase;
    private Point _cursor;
    private bool _cursorInside;
    private IEnumerable? _attachedItems;

    // 手动目标的拖动状态：记录按下时的图像坐标与原始多边形，移动时整体平移。
    private AnnotationObject? _dragTarget;
    private AnnotationPoint _dragOrigin = new();
    private List<AnnotationPoint>? _dragPoints;
    private bool _dragMoved;

    // 手动目标的缩放状态：记录控制点、按下时的多边形与包围盒，按对角锚点缩放。
    private AnnotationObject? _resizeTarget;
    private AnnotationResizeHandle _resizeHandle;
    private AnnotationPoint _resizeOrigin = new();
    private List<AnnotationPoint>? _resizePoints;
    private Rect _resizeBounds;
    private bool _resizeMoved;

    public ImageSource? ImageSource
    {
        get => (ImageSource?)GetValue(ImageSourceProperty);
        set => SetValue(ImageSourceProperty, value);
    }

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public AnnotationObject? SelectedObject
    {
        get => (AnnotationObject?)GetValue(SelectedObjectProperty);
        set => SetValue(SelectedObjectProperty, value);
    }

    public AnnotationTool Tool
    {
        get => (AnnotationTool)GetValue(ToolProperty);
        set => SetValue(ToolProperty, value);
    }

    public double BrushSize
    {
        get => (double)GetValue(BrushSizeProperty);
        set => SetValue(BrushSizeProperty, value);
    }

    public double Zoom
    {
        get => _zoom;
        private set
        {
            if (Math.Abs(_zoom - value) < 0.0001) return;
            _zoom = value;
            SetValue(ZoomProperty, value);
        }
    }

    /// <summary>笔刷或橡皮擦修改目标边界后触发，目标类别保持不变。</summary>
    public event EventHandler? GeometryChanged;

    /// <summary>缩放、平移或光标位置变化时触发，供底部状态栏显示。</summary>
    public event EventHandler? ViewChanged;

    /// <summary>光标对应的原图像素坐标；光标不在图像上时为 null。</summary>
    public AnnotationPoint? CursorImagePoint { get; private set; }

    /// <summary>在空白处双击时请求新建目标。</summary>
    public event EventHandler<AnnotationCreateEventArgs>? CreateObjectRequested;

    public void FitToView()
    {
        var (width, height) = ImagePixelSize();
        if (width <= 0 || height <= 0 || ActualWidth <= 1 || ActualHeight <= 1) return;

        const double margin = 20;
        var scale = Math.Min(
            Math.Max(1, ActualWidth - margin * 2) / width,
            Math.Max(1, ActualHeight - margin * 2) / height);
        _zoom = Math.Clamp(scale, 0.02, 20);
        _offset = new Vector(
            (ActualWidth - width * _zoom) / 2,
            (ActualHeight - height * _zoom) / 2);
        _fitted = true;
        SetValue(ZoomProperty, _zoom);
        InvalidateVisual();
        RaiseViewChanged();
    }

    public void ZoomIn() => ZoomAtCenter(1.25);

    public void ZoomOut() => ZoomAtCenter(1 / 1.25);

    private void ZoomAtCenter(double factor)
    {
        if (ImageSource is null) return;

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var before = ToImage(center);
        Zoom = Math.Clamp(_zoom * factor, 0.02, 20);
        var after = ToView(before);
        _offset += center - after;
        InvalidateVisual();
        RaiseViewChanged();
    }

    private void RaiseViewChanged()
    {
        CursorImagePoint = _cursorInside ? ToImage(_cursor) : null;
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 1 || height <= 1) return;

        dc.DrawRectangle(BackdropBrush, null, new Rect(0, 0, width, height));

        var image = ImageSource as BitmapSource;
        if (image is null) return;

        if (!_fitted) FitToView();

        var (imageWidth, imageHeight) = ImagePixelSize();
        var target = new Rect(_offset.X, _offset.Y, imageWidth * _zoom, imageHeight * _zoom);

        dc.DrawRectangle(ShadowBrush, null, new Rect(target.X + 4, target.Y + 5, target.Width, target.Height));
        dc.DrawImage(image, target);
        dc.DrawRectangle(null, FreezePen(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), 1), target);

        if (ItemsSource is not null)
        {
            var objects = ItemsSource.Cast<object>().OfType<AnnotationObject>().ToList();
            foreach (var obj in objects)
            {
                DrawObject(dc, obj, ReferenceEquals(obj, SelectedObject));
            }
        }

        if (_isStroking && _strokePoints.Count > 0)
        {
            DrawStrokePreview(dc);
        }

        if (_cursorInside && (Tool == AnnotationTool.Brush || Tool == AnnotationTool.Eraser))
        {
            var radius = BrushSize * _zoom;
            var brush = Tool == AnnotationTool.Eraser ? EraseBrush : WhiteBrush;
            dc.DrawEllipse(null, new Pen(brush, 1), _cursor, radius, radius);
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (!_fitted || sizeInfo.PreviousSize.Width <= 1 || sizeInfo.PreviousSize.Height <= 1)
        {
            FitToView();
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (ImageSource is null) return;

        var before = ToImage(e.GetPosition(this));
        var factor = e.Delta > 0 ? 1.12 : 1 / 1.12;
        Zoom = Math.Clamp(_zoom * factor, 0.02, 20);
        var after = ToView(before);
        var cursor = e.GetPosition(this);
        _offset += cursor - after;
        InvalidateVisual();
        RaiseViewChanged();
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();

        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            _isPanning = true;
            _lastPanPoint = e.GetPosition(this);
            CaptureMouse();
            Cursor = Cursors.Hand;
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var position = e.GetPosition(this);
        if (ImageSource is null) return;

        if (Tool == AnnotationTool.Select)
        {
            var imagePoint = ToImage(position);

            // 先命中当前选中手动框的缩放控制点，避免点在边缘时被整体拖动抢走。
            if (SelectedObject is { Source: AnnotationObjectSource.Manual } selected
                && TryHitResizeHandle(selected, position, out var handle))
            {
                BeginResize(selected, handle, ToImageRaw(position));
                e.Handled = true;
                return;
            }

            var hit = HitTest(imagePoint);
            if (e.ClickCount == 2 && hit is null)
            {
                CreateObjectRequested?.Invoke(this, new AnnotationCreateEventArgs(imagePoint));
                e.Handled = true;
                return;
            }

            SelectedObject = hit;
            if (hit is not null && hit.Source == AnnotationObjectSource.Manual)
            {
                BeginDrag(hit, ToImageRaw(position));
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (SelectedObject is null) return;
        if (!IsInsideImage(position)) return;

        _isStroking = true;
        _strokeTarget = SelectedObject;
        _strokeErase = Tool == AnnotationTool.Eraser;
        _strokePoints.Clear();
        _strokePoints.Add(ToImage(position));
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        _cursor = position;
        _cursorInside = IsInsideImage(position);

        if (_isPanning)
        {
            _offset += position - _lastPanPoint;
            _lastPanPoint = position;
            InvalidateVisual();
            RaiseViewChanged();
            return;
        }

        if (_resizeTarget is not null && e.LeftButton == MouseButtonState.Pressed)
        {
            var imagePoint = ToImageRaw(position);
            if (!_resizeMoved
                && Math.Abs(imagePoint.X - _resizeOrigin.X) + Math.Abs(imagePoint.Y - _resizeOrigin.Y) < 1.0)
            {
                return;
            }

            _resizeMoved = true;
            ApplyResize(imagePoint);
            return;
        }

        if (_dragTarget is not null && e.LeftButton == MouseButtonState.Pressed)
        {
            var imagePoint = ToImageRaw(position);
            var deltaX = imagePoint.X - _dragOrigin.X;
            var deltaY = imagePoint.Y - _dragOrigin.Y;

            if (!_dragMoved && Math.Abs(deltaX) + Math.Abs(deltaY) < 1.5) return;

            _dragMoved = true;
            ApplyDrag(deltaX, deltaY);
            return;
        }

        if (_isStroking && e.LeftButton == MouseButtonState.Pressed)
        {
            var imagePoint = ToImage(position);
            if (_strokePoints.Count == 0
                || Math.Abs(_strokePoints[^1].X - imagePoint.X) >= 1.2
                || Math.Abs(_strokePoints[^1].Y - imagePoint.Y) >= 1.2)
            {
                _strokePoints.Add(imagePoint);
                InvalidateVisual();
            }

            return;
        }

        if (Tool is AnnotationTool.Brush or AnnotationTool.Eraser)
        {
            InvalidateVisual();
        }
        else if (Tool == AnnotationTool.Select && e.LeftButton == MouseButtonState.Released)
        {
            Cursor = SelectedObject is { Source: AnnotationObjectSource.Manual } selected
                     && TryHitResizeHandle(selected, position, out var hover)
                ? CursorForHandle(hover)
                : Cursors.Arrow;
        }

        RaiseViewChanged();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (_resizeTarget is not null)
        {
            var changed = _resizeMoved;
            var target = _resizeTarget;
            EndResize();
            if (changed)
            {
                target.NotifyGeometryChanged();
                GeometryChanged?.Invoke(this, EventArgs.Empty);
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_dragTarget is not null)
        {
            var changed = _dragMoved;
            var target = _dragTarget;
            EndDrag();
            if (changed)
            {
                target.NotifyGeometryChanged();
                GeometryChanged?.Invoke(this, EventArgs.Empty);
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (!_isStroking) return;

        _isStroking = false;
        ReleaseMouseCapture();

        if (_strokeTarget is not null && _strokePoints.Count > 0)
        {
            ApplyStroke(_strokeTarget, _strokePoints, _strokeErase);
            GeometryChanged?.Invoke(this, EventArgs.Empty);
        }

        _strokeTarget = null;
        _strokePoints.Clear();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_isPanning && e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            _isPanning = false;
            ReleaseMouseCapture();
            Cursor = Cursors.Arrow;
            e.Handled = true;
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _cursorInside = false;
        CursorImagePoint = null;
        ViewChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void BeginDrag(AnnotationObject target, AnnotationPoint imagePoint)
    {
        ReleaseMouseCapture();
        _dragTarget = target;
        _dragOrigin = imagePoint;
        _dragPoints = target.Polygon.Select(point => point.Clone()).ToList();
        _dragMoved = false;
        CaptureMouse();
        Cursor = Cursors.SizeAll;
    }

    /// <summary>按图像坐标整体平移目标多边形，并限制在图像范围内。</summary>
    private void ApplyDrag(double deltaX, double deltaY)
    {
        if (_dragTarget is null || _dragPoints is null || _dragPoints.Count == 0) return;

        var (width, height) = ImagePixelSize();
        var minX = _dragPoints.Min(point => point.X);
        var maxX = _dragPoints.Max(point => point.X);
        var minY = _dragPoints.Min(point => point.Y);
        var maxY = _dragPoints.Max(point => point.Y);

        deltaX = Math.Clamp(deltaX, -minX, Math.Max(-minX, width - 1 - maxX));
        deltaY = Math.Clamp(deltaY, -minY, Math.Max(-minY, height - 1 - maxY));

        var polygon = _dragTarget.Polygon;
        if (polygon.Count != _dragPoints.Count) return;

        for (var i = 0; i < polygon.Count; i++)
        {
            polygon[i].X = _dragPoints[i].X + deltaX;
            polygon[i].Y = _dragPoints[i].Y + deltaY;
        }

        _dragTarget.NotifyGeometryChanged();
        InvalidateVisual();
    }

    private void EndDrag()
    {
        _dragTarget = null;
        _dragPoints = null;
        _dragMoved = false;
        ReleaseMouseCapture();
        Cursor = Cursors.Arrow;
    }

    private void BeginResize(AnnotationObject target, AnnotationResizeHandle handle, AnnotationPoint imagePoint)
    {
        ReleaseMouseCapture();
        _resizeTarget = target;
        _resizeHandle = handle;
        _resizeOrigin = imagePoint;
        _resizePoints = target.Polygon.Select(point => point.Clone()).ToList();
        var bounds = target.Bounds;
        _resizeBounds = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        _resizeMoved = false;
        CaptureMouse();
        Cursor = CursorForHandle(handle);
    }

    /// <summary>
    /// 按控制点缩放手动框：移动的边跟随光标，另一边保持锚定，
    /// 多边形顶点按包围盒比例映射，因此矩形框和任意多边形都能等比缩放。
    /// </summary>
    private void ApplyResize(AnnotationPoint imagePoint)
    {
        if (_resizeTarget is null || _resizePoints is null || _resizePoints.Count == 0) return;

        var (width, height) = ImagePixelSize();
        if (width <= 0 || height <= 0) return;

        var left = _resizeBounds.X;
        var top = _resizeBounds.Y;
        var right = _resizeBounds.Right;
        var bottom = _resizeBounds.Bottom;
        const double minSize = 3;

        var x = imagePoint.X;
        var y = imagePoint.Y;

        if (_resizeHandle is AnnotationResizeHandle.West or AnnotationResizeHandle.NorthWest
            or AnnotationResizeHandle.SouthWest)
        {
            left = Math.Clamp(x, 0, Math.Max(0, right - minSize));
        }

        if (_resizeHandle is AnnotationResizeHandle.East or AnnotationResizeHandle.NorthEast
            or AnnotationResizeHandle.SouthEast)
        {
            right = Math.Clamp(x, Math.Min(width - 1, left + minSize), Math.Max(0, width - 1));
        }

        if (_resizeHandle is AnnotationResizeHandle.North or AnnotationResizeHandle.NorthWest
            or AnnotationResizeHandle.NorthEast)
        {
            top = Math.Clamp(y, 0, Math.Max(0, bottom - minSize));
        }

        if (_resizeHandle is AnnotationResizeHandle.South or AnnotationResizeHandle.SouthWest
            or AnnotationResizeHandle.SouthEast)
        {
            bottom = Math.Clamp(y, Math.Min(height - 1, top + minSize), Math.Max(0, height - 1));
        }

        var oldWidth = _resizeBounds.Width;
        var oldHeight = _resizeBounds.Height;
        var scaleX = oldWidth > 0.0001 ? (right - left) / oldWidth : 0;
        var scaleY = oldHeight > 0.0001 ? (bottom - top) / oldHeight : 0;

        var polygon = _resizeTarget.Polygon;
        if (polygon.Count != _resizePoints.Count) return;

        for (var i = 0; i < polygon.Count; i++)
        {
            var origin = _resizePoints[i];
            polygon[i].X = oldWidth > 0.0001
                ? left + (origin.X - _resizeBounds.X) * scaleX
                : left;
            polygon[i].Y = oldHeight > 0.0001
                ? top + (origin.Y - _resizeBounds.Y) * scaleY
                : top;
        }

        _resizeTarget.NotifyGeometryChanged();
        InvalidateVisual();
    }

    private void EndResize()
    {
        _resizeTarget = null;
        _resizePoints = null;
        _resizeMoved = false;
        ReleaseMouseCapture();
        Cursor = Cursors.Arrow;
    }

    private bool TryHitResizeHandle(AnnotationObject obj, Point viewPoint, out AnnotationResizeHandle handle)
    {
        handle = default;
        if (obj.Polygon.Count < 3) return false;

        var bounds = obj.Bounds;
        var topLeft = ToView(new AnnotationPoint(bounds.X, bounds.Y));
        var rect = new Rect(topLeft.X, topLeft.Y, bounds.Width * _zoom, bounds.Height * _zoom);
        if (rect.Width <= 0 || rect.Height <= 0) return false;

        foreach (var candidate in Enum.GetValues<AnnotationResizeHandle>())
        {
            var center = GetHandleCenter(rect, candidate);
            if (Math.Abs(viewPoint.X - center.X) <= HandleHitRadius
                && Math.Abs(viewPoint.Y - center.Y) <= HandleHitRadius)
            {
                handle = candidate;
                return true;
            }
        }

        return false;
    }

    private static Point GetHandleCenter(Rect rect, AnnotationResizeHandle handle)
    {
        var x = handle switch
        {
            AnnotationResizeHandle.NorthWest or AnnotationResizeHandle.West or AnnotationResizeHandle.SouthWest
                => rect.Left,
            AnnotationResizeHandle.NorthEast or AnnotationResizeHandle.East or AnnotationResizeHandle.SouthEast
                => rect.Right,
            _ => rect.Left + rect.Width / 2
        };

        var y = handle switch
        {
            AnnotationResizeHandle.NorthWest or AnnotationResizeHandle.North or AnnotationResizeHandle.NorthEast
                => rect.Top,
            AnnotationResizeHandle.SouthWest or AnnotationResizeHandle.South or AnnotationResizeHandle.SouthEast
                => rect.Bottom,
            _ => rect.Top + rect.Height / 2
        };

        return new Point(x, y);
    }

    private static Cursor CursorForHandle(AnnotationResizeHandle handle) => handle switch
    {
        AnnotationResizeHandle.NorthWest or AnnotationResizeHandle.SouthEast => Cursors.SizeNWSE,
        AnnotationResizeHandle.NorthEast or AnnotationResizeHandle.SouthWest => Cursors.SizeNESW,
        AnnotationResizeHandle.North or AnnotationResizeHandle.South => Cursors.SizeNS,
        _ => Cursors.SizeWE
    };

    private void ApplyStroke(AnnotationObject target, IReadOnlyList<AnnotationPoint> points, bool erase)
    {
        var (width, height) = ImagePixelSize();
        if (width <= 0 || height <= 0) return;

        using var mask = MaskGeometry.PolygonToMask(target.Polygon, width, height);
        MaskGeometry.PaintStroke(mask, points, Math.Max(1, (int)Math.Round(BrushSize)), erase);

        var polygon = MaskGeometry.MaskToPolygon(mask, maxPoints: 512, epsilonRatio: 0.0015);
        if (polygon.Count >= 3)
        {
            target.Polygon = polygon;
            target.NotifyGeometryChanged();
        }
    }

    private void DrawObject(DrawingContext dc, AnnotationObject obj, bool selected)
    {
        if (obj.Polygon.Count < 3) return;

        var brush = ClassBrushes[Math.Abs(obj.ClassId) % ClassBrushes.Length];
        var geometry = BuildGeometry(obj.Polygon);
        if (geometry is null) return;

        var fill = brush.Clone();
        fill.Opacity = selected ? 0.34 : 0.20;
        fill.Freeze();

        var pen = selected
            ? new Pen(WhiteBrush, 2.4)
            : new Pen(brush, 1.6);
        pen.Freeze();

        dc.DrawGeometry(fill, pen, geometry);

        if (selected)
        {
            var bounds = obj.Bounds;
            var topLeft = ToView(new AnnotationPoint(bounds.X, bounds.Y));
            var rect = new Rect(topLeft, new Size(bounds.Width * _zoom, bounds.Height * _zoom));
            dc.DrawRectangle(null, BoundsPen, rect);

            if (obj.Source == AnnotationObjectSource.Manual && Tool == AnnotationTool.Select)
            {
                foreach (var handle in Enum.GetValues<AnnotationResizeHandle>())
                {
                    var center = GetHandleCenter(rect, handle);
                    var active = ReferenceEquals(obj, _resizeTarget) && handle == _resizeHandle;
                    var handleRect = new Rect(
                        center.X - HandleHalfSize,
                        center.Y - HandleHalfSize,
                        HandleHalfSize * 2,
                        HandleHalfSize * 2);
                    dc.DrawRectangle(HandleBrush, active ? HandleActivePen : HandlePen, handleRect);
                }
            }
        }

        var label = string.IsNullOrWhiteSpace(obj.ClassName) ? $"class_{obj.ClassId}" : obj.ClassName;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var text = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            LabelTypeface, 11, WhiteBrush, dpi);

        var anchor = ToView(new AnnotationPoint(obj.Bounds.X, obj.Bounds.Y));
        var labelRect = new Rect(anchor.X, Math.Max(0, anchor.Y - text.Height - 4), text.Width + 8, text.Height + 4);
        dc.DrawRectangle(LabelBrush, null, labelRect);
        dc.DrawText(text, new Point(labelRect.X + 4, labelRect.Y + 2));
    }

    private void DrawStrokePreview(DrawingContext dc)
    {
        if (_strokePoints.Count == 0) return;

        var brush = _strokeErase ? EraseBrush : WhiteBrush;
        var pen = new Pen(brush, Math.Max(1, BrushSize * _zoom));
        pen.Freeze();

        if (_strokePoints.Count == 1)
        {
            dc.DrawEllipse(brush, null, ToView(_strokePoints[0]),
                BrushSize * _zoom / 2, BrushSize * _zoom / 2);
            return;
        }

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(ToView(_strokePoints[0]), false, false);
            for (var i = 1; i < _strokePoints.Count; i++)
            {
                context.LineTo(ToView(_strokePoints[i]), true, false);
            }
        }

        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    private StreamGeometry? BuildGeometry(IReadOnlyList<AnnotationPoint> polygon)
    {
        if (polygon.Count < 3) return null;

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(ToView(polygon[0]), true, true);
            for (var i = 1; i < polygon.Count; i++)
            {
                context.LineTo(ToView(polygon[i]), true, false);
            }
        }

        geometry.Freeze();
        return geometry;
    }

    private AnnotationObject? HitTest(AnnotationPoint point)
    {
        if (ItemsSource is null) return null;

        var objects = ItemsSource.Cast<object>().OfType<AnnotationObject>().ToList();
        for (var i = objects.Count - 1; i >= 0; i--)
        {
            var obj = objects[i];
            if (obj.Polygon.Count < 3) continue;

            var bounds = obj.Bounds;
            if (point.X < bounds.X - 2 || point.X > bounds.Right + 2 ||
                point.Y < bounds.Y - 2 || point.Y > bounds.Bottom + 2) continue;

            if (MaskGeometry.ContainsPoint(obj.Polygon, point.X, point.Y)) return obj;
        }

        return null;
    }

    private Point ToView(AnnotationPoint point)
        => new(_offset.X + point.X * _zoom, _offset.Y + point.Y * _zoom);

    private AnnotationPoint ToImage(Point view)
    {
        var (width, height) = ImagePixelSize();
        var x = (view.X - _offset.X) / _zoom;
        var y = (view.Y - _offset.Y) / _zoom;
        return new AnnotationPoint(
            Math.Clamp(x, 0, Math.Max(0, width - 1)),
            Math.Clamp(y, 0, Math.Max(0, height - 1)));
    }

    /// <summary>不做边界裁剪的图像坐标，用于拖动位移计算，避免光标移出图像后位移被截断。</summary>
    private AnnotationPoint ToImageRaw(Point view)
        => new((view.X - _offset.X) / _zoom, (view.Y - _offset.Y) / _zoom);

    private bool IsInsideImage(Point view)
    {
        var (width, height) = ImagePixelSize();
        if (width <= 0 || height <= 0) return false;

        var x = (view.X - _offset.X) / _zoom;
        var y = (view.Y - _offset.Y) / _zoom;
        return x >= 0 && y >= 0 && x <= width - 1 && y <= height - 1;
    }

    private (int Width, int Height) ImagePixelSize()
    {
        if (ImageSource is BitmapSource bitmap) return (bitmap.PixelWidth, bitmap.PixelHeight);
        return ImageSource is null ? (0, 0) : ((int)ImageSource.Width, (int)ImageSource.Height);
    }

    private static void OnImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var canvas = (AnnotationCanvas)d;
        canvas._fitted = false;
        canvas.FitToView();
        canvas.InvalidateVisual();
    }

    private static void OnItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var canvas = (AnnotationCanvas)d;
        if (canvas._attachedItems is INotifyCollectionChanged oldCollection)
        {
            oldCollection.CollectionChanged -= canvas.OnCollectionChanged;
        }

        canvas._attachedItems = e.NewValue as IEnumerable;
        if (canvas._attachedItems is INotifyCollectionChanged newCollection)
        {
            newCollection.CollectionChanged += canvas.OnCollectionChanged;
        }

        canvas.InvalidateVisual();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => InvalidateVisual();

    private static object CoerceBrushSize(DependencyObject d, object baseValue)
        => Math.Clamp((double)baseValue, 1, 500);

    private static Brush[] BuildPalette()
    {
        var colors = new[]
        {
            Color.FromRgb(0x5B, 0xD8, 0xE8), Color.FromRgb(0x66, 0xBB, 0x6A),
            Color.FromRgb(0xFF, 0xB7, 0x4D), Color.FromRgb(0xEF, 0x53, 0x50),
            Color.FromRgb(0xAB, 0x47, 0xBC), Color.FromRgb(0x29, 0xB6, 0xF6),
            Color.FromRgb(0xFF, 0xD5, 0x4F), Color.FromRgb(0x8D, 0x6E, 0x63),
            Color.FromRgb(0x4D, 0xB6, 0xAC), Color.FromRgb(0xFF, 0x8A, 0x65)
        };

        return colors.Select(color =>
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return (Brush)brush;
        }).ToArray();
    }

    private static Brush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FreezePen(Color color, double thickness, DashStyle? dash = null)
    {
        var pen = new Pen(FreezeBrush(color), thickness);
        if (dash is not null) pen.DashStyle = dash;
        pen.Freeze();
        return pen;
    }
}
