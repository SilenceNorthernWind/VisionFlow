using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Models;
using VisionFlow.Data.Storage;
using VisionFlow.UI.Imaging;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

/// <summary>
/// 轮廓匹配的模板学习窗口：在图像上绘制 ROI 与掩膜，调整自动/手动学习参数，
/// 点击“学习模板”直接生成模板图并在窗口内预览。支持单模板/多模板模式。
/// </summary>
public partial class ContourTemplateEditorWindow : System.Windows.Window
{
    private enum DrawMode
    {
        RoiRect,
        RoiCircle,
        RoiPolygon,
        MaskRect,
        MaskCircle,
        MaskPolygon
    }

    private readonly NodeViewModel _node;
    private readonly Mat? _source;
    private readonly int _imageWidth;
    private readonly int _imageHeight;
    private readonly bool _hasImage;
    private readonly ObservableCollection<string> _templates = new();

    private bool _ready;
    private DrawMode _mode = DrawMode.RoiRect;
    private string _selectedTemplatePath = string.Empty;
    private bool _suppressTemplateSelection;

    private bool _moving;
    private bool _movingRoi;
    private int _movingMaskIndex = -1;
    private System.Windows.Point _moveStart;
    private System.Windows.Rect _moveRoiBounds;
    private System.Windows.Point _moveRoiCenter;
    private List<System.Windows.Point> _moveRoiPoints = new();
    private List<MaskRegion> _moveMasks = new();

    private RoiShape _roiShape = RoiShape.Rectangle;
    private System.Windows.Rect _roiBounds = System.Windows.Rect.Empty;
    private System.Windows.Point _roiCenter;
    private double _roiRadius;
    private bool _roiEnabled;
    private bool _suppressRoiSync;
    private readonly List<System.Windows.Point> _roiPoints = new();
    private bool _roiPolygonClosed;

    // 掩膜坐标始终保存在原图像素坐标系，学习/保存时再换算为 ROI 相对坐标。
    private readonly List<MaskRegion> _masks = new();
    private readonly List<System.Windows.Point> _maskPoints = new();
    private bool _maskPolygonClosed;

    private bool _dragging;
    private System.Windows.Point _dragStart;
    private System.Windows.Point _hoverPoint;
    private System.Windows.Rect _pendingRect;
    private System.Windows.Point _pendingCenter;
    private double _pendingRadius;

    public ContourTemplateEditorWindow(NodeViewModel node)
    {
        InitializeComponent();
        _node = node;
        Title = $"{node.Name} · 模板学习";
        WindowTitleText.Text = $"{node.Name} · 模板学习";

        _source = LoadSource(node);
        if (_source is not null && !_source.Empty())
        {
            _hasImage = true;
            _imageWidth = _source.Width;
            _imageHeight = _source.Height;

            var bitmap = MatPreview.ToBitmapSource(_source);
            if (bitmap is not null)
            {
                PreviewImage.Source = bitmap;
            }

            ImageHost.Width = Math.Max(1, _imageWidth);
            ImageHost.Height = Math.Max(1, _imageHeight);
            MaskLayer.Width = Math.Max(1, _imageWidth);
            MaskLayer.Height = Math.Max(1, _imageHeight);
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
        }

        LoadSettings();
        TemplateList.ItemsSource = _templates;
        _ready = true;
        if (_templates.Count > 0)
        {
            var initialTemplate = TemplatePathBox.Text.Trim();
            _suppressTemplateSelection = true;
            TemplateList.SelectedItem = _templates.FirstOrDefault(path =>
                string.Equals(path, initialTemplate, StringComparison.OrdinalIgnoreCase)) ?? _templates[0];
            _selectedTemplatePath = TemplateList.SelectedItem as string ?? string.Empty;
            if (_selectedTemplatePath.Length > 0)
            {
                LoadDrawingState(_selectedTemplatePath, preserveCurrentWhenMissing: true);
                TemplatePathBox.Text = _selectedTemplatePath;
            }
            _suppressTemplateSelection = false;
        }

        RefreshVisual();
        LoadExistingTemplate();
        UpdateModeHint();

        Closed += (_, _) => _source?.Dispose();
    }

    /// <summary>当前编辑的节点。</summary>
    public NodeViewModel Node => _node;

    private void LoadSettings()
    {
        var parameters = new NodeParameters(_node.Model.Parameters);

        LearnModeBox.SelectedIndex = string.Equals(
            parameters.GetString("LearnMode", "自动").Trim(), "手动", StringComparison.Ordinal) ? 1 : 0;
        ContrastBox.Text = parameters.GetString("ContrastThreshold", "60");
        ChainBox.Text = parameters.GetString("MinChainLength", "12");
        SpacingBox.Text = parameters.GetString("FeatureSpacing", "4");
        MaxFeaturesBox.Text = parameters.GetString("MaxFeatures", "80");

        var matchMode = parameters.GetString("MatchMode", "单模板");
        MatchModeBox.SelectedIndex = matchMode.Contains("多", StringComparison.Ordinal) ? 1 : 0;

        TemplatePathBox.Text = parameters.GetString("TemplatePath", string.Empty);
        var primaryTemplate = TemplatePathBox.Text.Trim();
        if (primaryTemplate.Length > 0)
        {
            _templates.Add(primaryTemplate);
        }

        foreach (var line in parameters.GetString("TemplateGroup", string.Empty)
                     .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = line.Trim();
            if (path.Length > 0 && !_templates.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _templates.Add(path);
            }
        }

        if (_hasImage)
        {
            _roiEnabled = parameters.GetBool("RoiEnabled", true);
            var geometry = RoiSupport.ResolveGeometry(parameters, _imageWidth, _imageHeight);
            if (geometry.Enabled)
            {
                _roiShape = geometry.Shape;
                _roiBounds = new System.Windows.Rect(
                    geometry.Bounds.X, geometry.Bounds.Y, geometry.Bounds.Width, geometry.Bounds.Height);
                _roiCenter = new System.Windows.Point(geometry.Center.X, geometry.Center.Y);
                _roiRadius = geometry.Radius;

                if (geometry.Shape == RoiShape.Polygon)
                {
                    _roiPoints.Clear();
                    foreach (var point in geometry.Points)
                    {
                        _roiPoints.Add(new System.Windows.Point(point.X, point.Y));
                    }

                    _roiPolygonClosed = _roiPoints.Count >= 3;
                }
            }
            else
            {
                _roiShape = RoiShape.Rectangle;
                _roiBounds = new System.Windows.Rect(0, 0, _imageWidth, _imageHeight);
            }
        }
        else
        {
            _roiShape = RoiShape.Rectangle;
            _roiBounds = System.Windows.Rect.Empty;
        }

        var offset = _roiBounds.IsEmpty ? new System.Windows.Rect(0, 0, 0, 0) : _roiBounds;
        foreach (var mask in ContourTemplateLearner.ParseMasks(parameters.GetString("MaskRegions", "[]")))
        {
            _masks.Add(OffsetMask(mask, offset.X, offset.Y));
        }

        SyncRoiSliders();
    }

    /// <summary>把当前 ROI 几何同步到滑动栏，避免鼠标绘制与滑块数值不一致。</summary>
    private void SyncRoiSliders()
    {
        if (_suppressRoiSync) return;

        _suppressRoiSync = true;
        try
        {
            var maxWidth = Math.Max(1, _hasImage ? _imageWidth : 4096);
            var maxHeight = Math.Max(1, _hasImage ? _imageHeight : 4096);
            RoiXSlider.Maximum = maxWidth;
            RoiYSlider.Maximum = maxHeight;
            RoiWSlider.Maximum = maxWidth;
            RoiHSlider.Maximum = maxHeight;

            var bounds = _roiBounds.IsEmpty
                ? new System.Windows.Rect(0, 0, maxWidth, maxHeight)
                : _roiBounds;
            RoiXSlider.Value = Math.Clamp(bounds.X, 0, maxWidth);
            RoiYSlider.Value = Math.Clamp(bounds.Y, 0, maxHeight);
            RoiWSlider.Value = Math.Clamp(bounds.Width, 1, maxWidth);
            RoiHSlider.Value = Math.Clamp(bounds.Height, 1, maxHeight);
            RoiEnabledBox.IsChecked = _roiEnabled;
            RoiSummaryText.Text = $"{bounds.Width:0} × {bounds.Height:0} px";
        }
        finally
        {
            _suppressRoiSync = false;
        }
    }

    private void OnRoiEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressRoiSync || !_ready) return;
        _roiEnabled = RoiEnabledBox.IsChecked == true;
    }

    private void OnRoiSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressRoiSync || !_ready || !_hasImage) return;

        var maxWidth = Math.Max(1, _imageWidth);
        var maxHeight = Math.Max(1, _imageHeight);
        var width = Math.Clamp(RoiWSlider.Value, 1, maxWidth);
        var height = Math.Clamp(RoiHSlider.Value, 1, maxHeight);
        var x = Math.Clamp(RoiXSlider.Value, 0, Math.Max(0, maxWidth - width));
        var y = Math.Clamp(RoiYSlider.Value, 0, Math.Max(0, maxHeight - height));

        _roiEnabled = true;
        _roiShape = RoiShape.Rectangle;
        _roiBounds = ClampRect(new System.Windows.Rect(x, y, width, height));
        RefreshVisual();
    }

    private void OnTemplateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppressTemplateSelection || TemplateList.SelectedItem is not string path
            || string.Equals(path, _selectedTemplatePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        SaveDrawingState(_selectedTemplatePath);
        _selectedTemplatePath = path;
        TemplatePathBox.Text = path;
        LoadDrawingState(path, preserveCurrentWhenMissing: false);
        LoadExistingTemplate();
        RefreshVisual();
        UpdateModeHint();
    }

    private void SaveDrawingState(string templatePath)
    {
        if (string.IsNullOrWhiteSpace(templatePath) || !_hasImage)
        {
            return;
        }

        try
        {
            var state = new TemplateStorage.TemplateDrawingState
            {
                RoiShape = RoiSupport.ToShapeText(_roiShape),
                RoiX = _roiBounds.X,
                RoiY = _roiBounds.Y,
                RoiWidth = _roiBounds.Width,
                RoiHeight = _roiBounds.Height,
                RoiCenterX = _roiShape == RoiShape.Circle ? _roiCenter.X : _roiBounds.X + _roiBounds.Width / 2d,
                RoiCenterY = _roiShape == RoiShape.Circle ? _roiCenter.Y : _roiBounds.Y + _roiBounds.Height / 2d,
                RoiRadius = _roiRadius,
                RoiPoints = _roiPoints.Select(point => new[] { point.X, point.Y }).ToList(),
                Masks = _masks.Select(mask => OffsetMask(mask, 0, 0)).ToList()
            };
            TemplateStorage.SaveDrawingState(templatePath, state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"保存模板绘制状态失败：{ex.Message}", "模板学习", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadDrawingState(string templatePath, bool preserveCurrentWhenMissing)
    {
        if (!_hasImage || string.IsNullOrWhiteSpace(templatePath))
        {
            return;
        }

        if (TemplateStorage.TryLoadDrawingState(templatePath, out var state, out var error) && state is not null)
        {
            _roiShape = RoiSupport.ParseShape(state.RoiShape);
            _roiBounds = new System.Windows.Rect(state.RoiX, state.RoiY, state.RoiWidth, state.RoiHeight);
            _roiCenter = new System.Windows.Point(state.RoiCenterX, state.RoiCenterY);
            _roiRadius = state.RoiRadius;
            _roiPoints.Clear();
            _roiPoints.AddRange(state.RoiPoints.Where(point => point.Length >= 2)
                .Select(point => new System.Windows.Point(point[0], point[1])));
            _roiPolygonClosed = _roiShape == RoiShape.Polygon && _roiPoints.Count >= 3;
            _masks.Clear();
            _masks.AddRange(state.Masks.Select(mask => OffsetMask(mask, 0, 0)));
            return;
        }

        if (!string.IsNullOrEmpty(error))
        {
            MessageBox.Show($"模板绘制状态读取失败：{error}", "模板学习", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        if (preserveCurrentWhenMissing)
        {
            return;
        }

        using var templateImage = Cv2.ImRead(templatePath, ImreadModes.Color);
        if (templateImage.Empty())
        {
            _roiShape = RoiShape.Rectangle;
            _roiBounds = new System.Windows.Rect(0, 0, _imageWidth, _imageHeight);
            _roiPoints.Clear();
            _masks.Clear();
            return;
        }

        var center = _roiBounds.IsEmpty
            ? new System.Windows.Point(_imageWidth / 2d, _imageHeight / 2d)
            : new System.Windows.Point(_roiBounds.X + _roiBounds.Width / 2d, _roiBounds.Y + _roiBounds.Height / 2d);
        var width = Math.Min(templateImage.Width, _imageWidth);
        var height = Math.Min(templateImage.Height, _imageHeight);
        _roiShape = RoiShape.Rectangle;
        _roiBounds = ClampRect(new System.Windows.Rect(center.X - width / 2d, center.Y - height / 2d, width, height));
        _roiPoints.Clear();
        _roiRadius = 0;
        _masks.Clear();
        var featureTemplate = ContourFeatureTemplate.Load(templatePath);
        if (featureTemplate is not null)
        {
            _masks.AddRange(featureTemplate.Masks.Select(mask => OffsetMask(mask, _roiBounds.X, _roiBounds.Y)));
        }
    }

    private void LoadExistingTemplate()
    {
        var path = TemplatePathBox.Text.Trim();
        if (path.Length == 0 || !File.Exists(path))
        {
            TemplateStatsText.Text = "尚未学习模板。";
            return;
        }

        try
        {
            using var image = Cv2.ImRead(path, ImreadModes.Color);
            if (!image.Empty())
            {
                TemplatePreviewImage.Source = MatPreview.ToBitmapSource(image);
            }
            else
            {
                TemplatePreviewImage.Source = null;
            }

            var template = ContourFeatureTemplate.Load(path);
            TemplateStatsText.Text = template is null
                ? $"当前模板：{System.IO.Path.GetFileName(path)}"
                : $"当前模板：{System.IO.Path.GetFileName(path)}\n特征点 {template.Points.Count} 个 · 阈值 {template.ContrastThreshold:0.#} · 模板 {template.Width}×{template.Height}";
        }
        catch (Exception ex)
        {
            TemplateStatsText.Text = $"当前模板读取失败：{ex.Message}";
        }
    }

    private static Mat? LoadSource(NodeViewModel node)
    {
        try
        {
            return ToMat(node.RawOriginal) ?? ToMat(node.RawPreview);
        }
        catch
        {
            return null;
        }
    }

    private static Mat? ToMat(object? value)
    {
        switch (value)
        {
            case OpenCvImagePayload payload:
                return payload.Mat.Clone();

            case Mat mat:
                return mat.Clone();

            case BitmapSource bitmap:
                try
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = new MemoryStream();
                    encoder.Save(stream);
                    return Cv2.ImDecode(stream.ToArray(), ImreadModes.Color);
                }
                catch
                {
                    return null;
                }

            default:
                return null;
        }
    }

    private bool IsRoiMode => _mode is DrawMode.RoiRect or DrawMode.RoiCircle or DrawMode.RoiPolygon;

    private bool IsPolygonMode => _mode is DrawMode.RoiPolygon or DrawMode.MaskPolygon;

    private List<System.Windows.Point> ActivePolygon => IsRoiMode ? _roiPoints : _maskPoints;

    private bool ActivePolygonClosed => IsRoiMode ? _roiPolygonClosed : _maskPolygonClosed;

    private void OnDrawModeChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        _mode = ReferenceEquals(sender, RoiCircleRadio) ? DrawMode.RoiCircle
            : ReferenceEquals(sender, RoiPolygonRadio) ? DrawMode.RoiPolygon
            : ReferenceEquals(sender, MaskRectRadio) ? DrawMode.MaskRect
            : ReferenceEquals(sender, MaskCircleRadio) ? DrawMode.MaskCircle
            : ReferenceEquals(sender, MaskPolygonRadio) ? DrawMode.MaskPolygon
            : DrawMode.RoiRect;

        _dragging = false;
        _pendingRect = System.Windows.Rect.Empty;
        _pendingRadius = 0;
        Overlay.ReleaseMouseCapture();

        // 从多边形的绘制中途切换出去时，丢弃未闭合的掩膜顶点。
        if (!IsRoiMode && _maskPoints.Count > 0)
        {
            _maskPoints.Clear();
            _maskPolygonClosed = false;
        }

        RefreshVisual();
        UpdateModeHint();
    }

    private void UpdateModeHint()
    {
        ShapeHintText.Text = _mode switch
        {
            DrawMode.RoiCircle => "ROI：按住左键从圆心拖出半径。",
            DrawMode.RoiPolygon => "ROI：连续点击顶点，双击或右键闭合。",
            DrawMode.MaskRect => "掩膜：按住左键拖动画出矩形屏蔽区。",
            DrawMode.MaskCircle => "掩膜：按住左键从圆心拖出半径。",
            DrawMode.MaskPolygon => "掩膜：连续点击顶点，双击或右键闭合。",
            _ => _hasImage ? "ROI：按住左键拖动画出矩形。" : "当前节点没有可参考图像。"
        };
    }

    private void OnOverlayMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_hasImage)
        {
            return;
        }

        var position = ClampPoint(e.GetPosition(Overlay));

        if (!Keyboard.IsKeyDown(Key.LeftShift) && !Keyboard.IsKeyDown(Key.RightShift)
            && TryBeginMove(position))
        {
            e.Handled = true;
            return;
        }

        if (IsPolygonMode)
        {
            var points = ActivePolygon;

            if (e.ClickCount >= 2)
            {
                if (points.Count > 0 && Distance(points[^1], position) <= 3)
                {
                    points.RemoveAt(points.Count - 1);
                }

                ClosePolygon();
                e.Handled = true;
                return;
            }

            if (ActivePolygonClosed)
            {
                points.Clear();
                SetActivePolygonClosed(false);
            }

            if (points.Count >= 3 && Distance(points[0], position) <= 8)
            {
                ClosePolygon();
                e.Handled = true;
                return;
            }

            if (points.Count == 0 || Distance(points[^1], position) > 1)
            {
                points.Add(position);
            }

            if (IsRoiMode)
            {
                _roiShape = RoiShape.Polygon;
                _roiBounds = BoundsOfPoints(_roiPoints);
            }

            _hoverPoint = position;
            RefreshVisual();
            e.Handled = true;
            return;
        }

        _dragging = true;
        _dragStart = position;
        _pendingCenter = position;
        _pendingRadius = 0;
        _pendingRect = new System.Windows.Rect(position, position);
        Overlay.CaptureMouse();
        RefreshVisual();
        e.Handled = true;
    }

    private void OnOverlayMouseMove(object sender, MouseEventArgs e)
    {
        if (!_hasImage)
        {
            return;
        }

        var position = ClampPoint(e.GetPosition(Overlay));
        _hoverPoint = position;

        if (_moving)
        {
            MoveSelected(position);
            RefreshVisual();
            e.Handled = true;
            return;
        }

        if (_dragging)
        {
            if (_mode is DrawMode.RoiCircle or DrawMode.MaskCircle)
            {
                _pendingRadius = Distance(_pendingCenter, position);
            }
            else
            {
                _pendingRect = Normalize(new System.Windows.Rect(_dragStart, position));
            }

            RefreshVisual();
            e.Handled = true;
            return;
        }

        if (IsPolygonMode && ActivePolygon.Count > 0 && !ActivePolygonClosed)
        {
            RefreshVisual();
        }
    }

    private void OnOverlayMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_moving)
        {
            _moving = false;
            _movingRoi = false;
            _movingMaskIndex = -1;
            Overlay.ReleaseMouseCapture();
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

        if (_mode is DrawMode.RoiCircle or DrawMode.MaskCircle)
        {
            var radius = Math.Max(1, _pendingRadius);
            if (_mode == DrawMode.RoiCircle)
            {
                _roiShape = RoiShape.Circle;
                _roiCenter = _pendingCenter;
                _roiRadius = radius;
                _roiBounds = CircleBounds(_roiCenter, _roiRadius);
                _roiPoints.Clear();
                _roiPolygonClosed = false;
            }
            else
            {
                AddMask(new MaskRegion
                {
                    Type = "circle",
                    X = _pendingCenter.X,
                    Y = _pendingCenter.Y,
                    Radius = radius
                });
            }
        }
        else
        {
            var rect = ClampRect(_pendingRect);
            if (rect.Width >= 1 && rect.Height >= 1)
            {
                if (_mode == DrawMode.RoiRect)
                {
                    _roiShape = RoiShape.Rectangle;
                    _roiBounds = rect;
                    _roiPoints.Clear();
                    _roiPolygonClosed = false;
                }
                else if (_mode == DrawMode.MaskRect)
                {
                    AddMask(new MaskRegion
                    {
                        Type = "rect",
                        X = rect.X,
                        Y = rect.Y,
                        Width = rect.Width,
                        Height = rect.Height
                    });
                }
            }
        }

        _pendingRect = System.Windows.Rect.Empty;
        _pendingRadius = 0;
        RefreshVisual();
        e.Handled = true;
    }

    private bool TryBeginMove(System.Windows.Point position)
    {
        if (IsRoiMode && TryBeginRoiMove(position))
        {
            return true;
        }

        for (var i = _masks.Count - 1; i >= 0; i--)
        {
            if (!ContainsMask(_masks[i], position))
            {
                continue;
            }

            _moving = true;
            _movingMaskIndex = i;
            _movingRoi = false;
            _moveStart = position;
            _moveMasks = _masks.Select(mask => OffsetMask(mask, 0, 0)).ToList();
            Overlay.CaptureMouse();
            return true;
        }

        return TryBeginRoiMove(position);
    }

    private bool TryBeginRoiMove(System.Windows.Point position)
    {
        if (!ContainsRoi(position))
        {
            return false;
        }

        _moving = true;
        _movingRoi = true;
        _movingMaskIndex = -1;
        _moveStart = position;
        _moveRoiBounds = _roiBounds;
        _moveRoiCenter = _roiCenter;
        _moveRoiPoints = _roiPoints.ToList();
        Overlay.CaptureMouse();
        return true;
    }

    private void MoveSelected(System.Windows.Point position)
    {
        var dx = position.X - _moveStart.X;
        var dy = position.Y - _moveStart.Y;
        if (_movingMaskIndex >= 0 && _movingMaskIndex < _moveMasks.Count)
        {
            var bounds = MaskBounds(_moveMasks[_movingMaskIndex]);
            dx = ClampMoveDelta(dx, bounds.Left, bounds.Width, _imageWidth);
            dy = ClampMoveDelta(dy, bounds.Top, bounds.Height, _imageHeight);
            _masks[_movingMaskIndex] = OffsetMask(_moveMasks[_movingMaskIndex], dx, dy);
            return;
        }

        if (!_movingRoi)
        {
            return;
        }

        dx = ClampMoveDelta(dx, _moveRoiBounds.Left, _moveRoiBounds.Width, _imageWidth);
        dy = ClampMoveDelta(dy, _moveRoiBounds.Top, _moveRoiBounds.Height, _imageHeight);
        _roiBounds = new System.Windows.Rect(_moveRoiBounds.X + dx, _moveRoiBounds.Y + dy,
            _moveRoiBounds.Width, _moveRoiBounds.Height);
        _roiCenter = new System.Windows.Point(_moveRoiCenter.X + dx, _moveRoiCenter.Y + dy);
        _roiPoints.Clear();
        _roiPoints.AddRange(_moveRoiPoints.Select(point => new System.Windows.Point(point.X + dx, point.Y + dy)));
    }

    private static double ClampMoveDelta(double delta, double start, double size, double limit)
        => size >= limit ? 0 : Math.Clamp(delta, -start, limit - start - size);

    private bool ContainsRoi(System.Windows.Point point)
    {
        return _roiShape switch
        {
            RoiShape.Circle => Distance(point, _roiCenter) <= _roiRadius,
            RoiShape.Polygon when _roiPoints.Count >= 3 => ContainsPolygon(point, _roiPoints),
            _ => !_roiBounds.IsEmpty && _roiBounds.Contains(point)
        };
    }

    private static bool ContainsMask(MaskRegion mask, System.Windows.Point point)
    {
        return (mask.Type ?? "rect").Trim().ToLowerInvariant() switch
        {
            "circle" => (point.X - mask.X) * (point.X - mask.X) + (point.Y - mask.Y) * (point.Y - mask.Y)
                <= mask.Radius * mask.Radius,
            "polygon" when mask.Points is { Count: >= 3 } => ContainsPolygon(point,
                mask.Points.Where(item => item.Count >= 2)
                    .Select(item => new System.Windows.Point(item[0], item[1])).ToList()),
            _ => new System.Windows.Rect(mask.X, mask.Y, mask.Width, mask.Height).Contains(point)
        };
    }

    private static System.Windows.Rect MaskBounds(MaskRegion mask)
        => string.Equals(mask.Type, "circle", StringComparison.OrdinalIgnoreCase)
            ? new System.Windows.Rect(mask.X - mask.Radius, mask.Y - mask.Radius, mask.Radius * 2, mask.Radius * 2)
            : string.Equals(mask.Type, "polygon", StringComparison.OrdinalIgnoreCase) && mask.Points is { Count: >= 3 }
                ? BoundsOfPoints(mask.Points.Where(item => item.Count >= 2)
                    .Select(item => new System.Windows.Point(item[0], item[1])).ToList())
                : new System.Windows.Rect(mask.X, mask.Y, mask.Width, mask.Height);

    private static bool ContainsPolygon(System.Windows.Point point, IReadOnlyList<System.Windows.Point> points)
    {
        var inside = false;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
        {
            var current = points[i];
            var previous = points[j];
            if ((current.Y > point.Y) != (previous.Y > point.Y)
                && point.X < (previous.X - current.X) * (point.Y - current.Y)
                / (previous.Y - current.Y + 1e-12) + current.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private void OnOverlayMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsPolygonMode && ActivePolygon.Count >= 3 && !ActivePolygonClosed)
        {
            ClosePolygon();
            e.Handled = true;
        }
    }

    private void OnClosePolygonClick(object sender, RoutedEventArgs e) => ClosePolygon();

    private void ClosePolygon()
    {
        var points = ActivePolygon;
        if (points.Count < 3)
        {
            return;
        }

        if (IsRoiMode)
        {
            _roiShape = RoiShape.Polygon;
            _roiPolygonClosed = true;
            _roiBounds = BoundsOfPoints(points);
        }
        else
        {
            var polygon = new MaskRegion
            {
                Type = "polygon",
                X = points.Min(p => p.X),
                Y = points.Min(p => p.Y),
                Width = points.Max(p => p.X) - points.Min(p => p.X),
                Height = points.Max(p => p.Y) - points.Min(p => p.Y),
                Points = points.Select(p => new List<double> { p.X, p.Y }).ToList()
            };

            AddMask(polygon);
            _maskPoints.Clear();
            _maskPolygonClosed = false;
        }

        RefreshVisual();
    }

    private void SetActivePolygonClosed(bool closed)
    {
        if (IsRoiMode)
        {
            _roiPolygonClosed = closed;
        }
        else
        {
            _maskPolygonClosed = closed;
        }
    }

    private void AddMask(MaskRegion mask)
    {
        // 面积过小的误触直接忽略。
        if (string.Equals(mask.Type, "circle", StringComparison.OrdinalIgnoreCase))
        {
            if (mask.Radius < 1)
            {
                return;
            }
        }
        else if (string.Equals(mask.Type, "polygon", StringComparison.OrdinalIgnoreCase))
        {
            if (mask.Points is not { Count: >= 3 })
            {
                return;
            }
        }
        else if (mask.Width < 1 || mask.Height < 1)
        {
            return;
        }

        _masks.Add(mask);
    }

    private void OnFullImageClick(object sender, RoutedEventArgs e)
    {
        if (!_hasImage)
        {
            return;
        }

        _roiShape = RoiShape.Rectangle;
        _roiBounds = new System.Windows.Rect(0, 0, _imageWidth, _imageHeight);
        _roiPoints.Clear();
        _roiPolygonClosed = false;
        _roiRadius = 0;
        RefreshVisual();
    }

    private void OnClearMasksClick(object sender, RoutedEventArgs e)
    {
        _masks.Clear();
        _maskPoints.Clear();
        _maskPolygonClosed = false;
        RefreshVisual();
    }

    private void RefreshVisual()
    {
        RoiRect.Visibility = Visibility.Collapsed;
        RoiPolygon.Visibility = Visibility.Collapsed;
        RoiEllipse.Visibility = Visibility.Collapsed;
        RoiCenterDot.Visibility = Visibility.Collapsed;
        GhostRect.Visibility = Visibility.Collapsed;
        GhostCircle.Visibility = Visibility.Collapsed;
        PolygonPreviewShape.Visibility = Visibility.Collapsed;
        PolygonPreviewLine.Visibility = Visibility.Collapsed;

        var points = ActivePolygon;
        var previewingPolygon = IsPolygonMode && points.Count > 0 && !ActivePolygonClosed;

        if (_mode is not DrawMode.RoiPolygon and not DrawMode.MaskPolygon
            && _roiShape == RoiShape.Polygon && _roiPoints.Count >= 3)
        {
            // 切换到其他工具时仍保留已完成的 ROI 多边形显示。
            RoiPolygon.Points = new PointCollection(_roiPoints);
            RoiPolygon.Visibility = Visibility.Visible;
        }
        else
        {
            switch (_roiShape)
            {
                case RoiShape.Circle when _roiRadius >= 1:
                {
                    Canvas.SetLeft(RoiEllipse, _roiCenter.X - _roiRadius);
                    Canvas.SetTop(RoiEllipse, _roiCenter.Y - _roiRadius);
                    RoiEllipse.Width = _roiRadius * 2;
                    RoiEllipse.Height = _roiRadius * 2;
                    RoiEllipse.Visibility = Visibility.Visible;

                    Canvas.SetLeft(RoiCenterDot, _roiCenter.X - 4);
                    Canvas.SetTop(RoiCenterDot, _roiCenter.Y - 4);
                    RoiCenterDot.Visibility = Visibility.Visible;
                    break;
                }

                case RoiShape.Polygon when _roiPoints.Count >= 3:
                    RoiPolygon.Points = new PointCollection(_roiPoints);
                    RoiPolygon.Visibility = Visibility.Visible;
                    break;

                case RoiShape.Polygon when _mode == DrawMode.RoiPolygon && _roiPoints.Count > 0:
                    break;

                default:
                    if (!_roiBounds.IsEmpty && _roiBounds.Width >= 1 && _roiBounds.Height >= 1)
                    {
                        Canvas.SetLeft(RoiRect, _roiBounds.X);
                        Canvas.SetTop(RoiRect, _roiBounds.Y);
                        RoiRect.Width = _roiBounds.Width;
                        RoiRect.Height = _roiBounds.Height;
                        RoiRect.Visibility = Visibility.Visible;
                    }

                    break;
            }
        }

        DrawMasks();

        if (_dragging)
        {
            if (_mode is DrawMode.RoiCircle or DrawMode.MaskCircle)
            {
                var radius = Math.Max(0, _pendingRadius);
                if (radius >= 1)
                {
                    Canvas.SetLeft(GhostCircle, _pendingCenter.X - radius);
                    Canvas.SetTop(GhostCircle, _pendingCenter.Y - radius);
                    GhostCircle.Width = radius * 2;
                    GhostCircle.Height = radius * 2;
                    GhostCircle.Visibility = Visibility.Visible;
                }
            }
            else if (_pendingRect.Width >= 1 && _pendingRect.Height >= 1)
            {
                Canvas.SetLeft(GhostRect, _pendingRect.X);
                Canvas.SetTop(GhostRect, _pendingRect.Y);
                GhostRect.Width = _pendingRect.Width;
                GhostRect.Height = _pendingRect.Height;
                GhostRect.Visibility = Visibility.Visible;
            }
        }

        if (previewingPolygon)
        {
            PolygonPreviewShape.Points = new PointCollection(points);
            PolygonPreviewShape.Visibility = Visibility.Visible;

            var last = points[^1];
            PolygonPreviewLine.X1 = last.X;
            PolygonPreviewLine.Y1 = last.Y;
            PolygonPreviewLine.X2 = _hoverPoint.X;
            PolygonPreviewLine.Y2 = _hoverPoint.Y;
            PolygonPreviewLine.Visibility = Visibility.Visible;
        }

        ClosePolygonButton.Visibility = IsPolygonMode && points.Count >= 3 && !ActivePolygonClosed
            ? Visibility.Visible
            : Visibility.Collapsed;

        SizeText.Text = _hasImage
            ? $"{_imageWidth} × {_imageHeight} px · ROI {_roiBounds.Width:0}×{_roiBounds.Height:0} · 掩膜 {_masks.Count}"
            : "无图像";

        SyncRoiSliders();
    }

    private void DrawMasks()
    {
        MaskLayer.Children.Clear();

        for (var i = 0; i < _masks.Count; i++)
        {
            var mask = _masks[i];
            FrameworkElement? shape = null;

            switch ((mask.Type ?? "rect").Trim().ToLowerInvariant())
            {
                case "circle":
                    shape = new Ellipse
                    {
                        Width = Math.Max(1, mask.Radius * 2),
                        Height = Math.Max(1, mask.Radius * 2)
                    };
                    Canvas.SetLeft(shape, mask.X - mask.Radius);
                    Canvas.SetTop(shape, mask.Y - mask.Radius);
                    break;

                case "polygon" when mask.Points is { Count: >= 3 }:
                    var polygon = new Polygon
                    {
                        Points = new PointCollection(mask.Points
                            .Where(p => p.Count >= 2)
                            .Select(p => new System.Windows.Point(p[0], p[1])))
                    };
                    shape = polygon;
                    break;

                default:
                    shape = new Rectangle
                    {
                        Width = Math.Max(1, mask.Width),
                        Height = Math.Max(1, mask.Height)
                    };
                    Canvas.SetLeft(shape, mask.X);
                    Canvas.SetTop(shape, mask.Y);
                    break;
            }

            if (shape is null)
            {
                continue;
            }

            if (shape is System.Windows.Shapes.Shape drawable)
            {
                drawable.Stroke = new SolidColorBrush(Color.FromRgb(255, 82, 82));
                drawable.StrokeThickness = 1.5;
                drawable.Fill = new SolidColorBrush(Color.FromArgb(46, 255, 82, 82));
                drawable.IsHitTestVisible = true;
            }

            MaskLayer.Children.Add(shape);

            var label = new TextBlock
            {
                Text = $"M{i + 1}",
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(255, 138, 128)),
                IsHitTestVisible = false
            };

            Canvas.SetLeft(label, mask.X + 2);
            Canvas.SetTop(label, Math.Max(0, mask.Y + 2));
            MaskLayer.Children.Add(label);
        }
    }

    private void OnBrowseTemplateClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "选择模板图片保存位置",
            Filter = "PNG 图像 (*.png)|*.png|JPEG 图像 (*.jpg)|*.jpg",
            FileName = System.IO.Path.GetFileName(TemplatePathBox.Text.Trim()) is { Length: > 0 } name
                ? name
                : $"{_node.Name}_template.png",
            InitialDirectory = Directory.Exists(AppPaths.Root) ? AppPaths.Root : null
        };

        if (dialog.ShowDialog() == true)
        {
            TemplatePathBox.Text = dialog.FileName;
        }
    }

    /// <summary>
    /// “添加模板”直接用当前图像与 ROI 学习一套新模板，保存为缓存目录下的新文件，
    /// 追加到多模板列表，不覆盖已有主模板。
    /// </summary>
    private void OnAddTemplateClick(object sender, RoutedEventArgs e)
    {
        if (!_hasImage || _source is null || _source.Empty())
        {
            MessageBox.Show("请先运行该节点或上游节点获得输入图像，再添加模板。",
                "添加模板", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var rect = ClampRect(_roiBounds);
        if (rect.Width < 1 || rect.Height < 1)
        {
            MessageBox.Show("请先在图像上绘制有效的 ROI 区域。",
                "添加模板", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var templatePath = TemplateStorage.CreateTemplatePath(_node.Name);
        if (!LearnCurrent(templatePath, setPrimary: false, out var template))
        {
            return;
        }

        SaveDrawingState(templatePath);
        if (MatchModeBox.SelectedIndex == 0)
        {
            MatchModeBox.SelectedIndex = 1;
        }

        if (!_templates.Contains(templatePath, StringComparer.OrdinalIgnoreCase))
        {
            _templates.Add(templatePath);
        }

        TemplateList.SelectedItem = templatePath;
        WriteParametersForCurrent(templatePath, template!, setPrimary: false);
        FooterHintText.Text = $"已添加第 {_templates.Count} 套模板：{templatePath}";
    }

    /// <summary>从已有图片文件添加模板（保留旧的文件选择方式）。</summary>
    private void OnAddTemplateFromFileClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要加入多模板列表的模板图片",
            Filter = "图像文件 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|所有文件 (*.*)|*.*",
            Multiselect = true,
            InitialDirectory = Directory.Exists(AppPaths.Root) ? AppPaths.Root : null
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        foreach (var file in dialog.FileNames)
        {
            if (!_templates.Contains(file, StringComparer.OrdinalIgnoreCase))
            {
                _templates.Add(file);
            }
        }

        if (MatchModeBox.SelectedIndex == 0 && _templates.Count > 0)
        {
            MatchModeBox.SelectedIndex = 1;
        }
    }

    private void OnRemoveTemplateClick(object sender, RoutedEventArgs e)
    {
        if (TemplateList.SelectedItem is string selected)
        {
            _templates.Remove(selected);
        }
    }

    private void OnMatchModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        FooterHintText.Text = MatchModeBox.SelectedIndex == 1
            ? "多模板模式：运行时会逐一匹配主模板与列表中的模板，取最高分。"
            : "单模板模式：运行时只匹配主模板。";
    }

    private void OnLearnClick(object sender, RoutedEventArgs e)
    {
        if (!_hasImage || _source is null || _source.Empty())
        {
            MessageBox.Show("请先运行该节点或上游节点获得输入图像，再学习模板。",
                "学习模板", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var templatePath = TemplatePathBox.Text.Trim();
        if (templatePath.Length == 0)
        {
            var dialog = new SaveFileDialog
            {
                Title = "保存学习模板",
                Filter = "PNG 图像 (*.png)|*.png|JPEG 图像 (*.jpg)|*.jpg",
                FileName = $"{_node.Name}_template.png",
                InitialDirectory = Directory.Exists(AppPaths.Root) ? AppPaths.Root : null
            };

            if (dialog.ShowDialog() != true)
            {
                return;
            }

            templatePath = dialog.FileName;
            TemplatePathBox.Text = templatePath;
        }

        if (!LearnCurrent(templatePath, setPrimary: true, out var template))
        {
            return;
        }

        SaveDrawingState(templatePath);
        if (MatchModeBox.SelectedIndex == 1
            && !_templates.Contains(templatePath, StringComparer.OrdinalIgnoreCase))
        {
            _templates.Add(templatePath);
        }

        WriteParametersForCurrent(templatePath, template!, setPrimary: true);
        RefreshVisual();
        FooterHintText.Text = $"模板已保存到 {templatePath}";
    }

    /// <summary>按当前 ROI、掩膜与学习参数生成模板并保存到指定路径。</summary>
    private bool LearnCurrent(string templatePath, bool setPrimary, out ContourFeatureTemplate? template)
    {
        template = null;
        if (!_hasImage || _source is null || _source.Empty())
        {
            return false;
        }

        var rect = ClampRect(_roiBounds);
        if (rect.Width < 1 || rect.Height < 1)
        {
            MessageBox.Show("请先在图像上绘制有效的 ROI 区域。",
                "学习模板", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        try
        {
            using var working = _source.Clone();
            ApplyRoiShape(working, rect);

            var options = new ContourLearnOptions
            {
                Automatic = LearnModeBox.SelectedIndex == 0,
                ContrastThreshold = ParseDouble(ContrastBox.Text, 60),
                MinChainLength = (int)ParseDouble(ChainBox.Text, 12),
                Spacing = Math.Max(1, ParseDouble(SpacingBox.Text, 4)),
                MaxFeatures = (int)ParseDouble(MaxFeaturesBox.Text, 80),
                Masks = MasksRelativeTo(rect)
            };

            var cvRect = new OpenCvSharp.Rect(
                (int)Math.Round(rect.X), (int)Math.Round(rect.Y),
                Math.Max(1, (int)Math.Round(rect.Width)), Math.Max(1, (int)Math.Round(rect.Height)));
            template = ContourTemplateLearner.Learn(working, cvRect, options);
            var annotated = ContourTemplateLearner.Save(working, cvRect, template, templatePath);

            TemplatePreviewImage.Source = MatPreview.ToBitmapSource(annotated);
            TemplateStatsText.Text =
                $"模板已生成：{System.IO.Path.GetFileName(templatePath)}\n" +
                $"特征点 {template.Points.Count} 个 · 阈值 {template.ContrastThreshold:0.#} · " +
                $"基准中心 ({rect.X + rect.Width / 2d:0.#}, {rect.Y + rect.Height / 2d:0.#})";

            if (setPrimary)
            {
                TemplatePathBox.Text = templatePath;
            }

            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存模板失败：{ex.Message}", "学习模板", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>把当前学习参数写回节点；setPrimary=false 时只追加多模板，不覆盖主模板路径。</summary>
    private void WriteParametersForCurrent(string templatePath, ContourFeatureTemplate template, bool setPrimary)
    {
        var rect = ClampRect(_roiBounds);
        WriteLearnParameters(templatePath, rect, template, setPrimary);
        _node.NotifyChanged();
    }

    /// <summary>把非矩形 ROI 的形状外像素置黑，特征点只从 ROI 形状内部提取。</summary>
    private void ApplyRoiShape(Mat image, System.Windows.Rect rect)
    {
        if (_roiShape == RoiShape.Rectangle)
        {
            return;
        }

        using var view = new Mat(image, new OpenCvSharp.Rect(
            (int)Math.Round(rect.X), (int)Math.Round(rect.Y),
            Math.Max(1, (int)Math.Round(rect.Width)), Math.Max(1, (int)Math.Round(rect.Height))));
        using var mask = new Mat(view.Rows, view.Cols, MatType.CV_8UC1, Scalar.All(0));

        if (_roiShape == RoiShape.Circle)
        {
            Cv2.Circle(mask,
                new OpenCvSharp.Point(
                    (int)Math.Round(_roiCenter.X - rect.X),
                    (int)Math.Round(_roiCenter.Y - rect.Y)),
                (int)Math.Round(_roiRadius), Scalar.All(255), -1, LineTypes.AntiAlias);
        }
        else if (_roiPoints.Count >= 3)
        {
            var polygon = _roiPoints
                .Select(p => new OpenCvSharp.Point(
                    (int)Math.Round(p.X - rect.X),
                    (int)Math.Round(p.Y - rect.Y)))
                .ToArray();
            Cv2.FillPoly(mask, new[] { polygon }, Scalar.All(255), LineTypes.AntiAlias);
        }
        else
        {
            return;
        }

        using var inverse = new Mat();
        Cv2.BitwiseNot(mask, inverse);
        view.SetTo(Scalar.All(0), inverse);
    }

    private List<MaskRegion> MasksRelativeTo(System.Windows.Rect rect)
        => _masks.Select(mask => OffsetMask(mask, -rect.X, -rect.Y)).ToList();

    private static MaskRegion OffsetMask(MaskRegion source, double dx, double dy)
    {
        var result = new MaskRegion
        {
            Type = source.Type,
            X = source.X + dx,
            Y = source.Y + dy,
            Width = source.Width,
            Height = source.Height,
            Radius = source.Radius
        };

        if (source.Points is not null)
        {
            result.Points = source.Points
                .Select(p => p.Count >= 2 ? new List<double> { p[0] + dx, p[1] + dy } : new List<double>(p))
                .ToList();
        }

        return result;
    }

    private void WriteLearnParameters(
        string templatePath,
        System.Windows.Rect rect,
        ContourFeatureTemplate template,
        bool setPrimary = true)
    {
        if (setPrimary)
        {
            Write("TemplatePath", templatePath);
        }

        Write("ReferenceX", (rect.X + rect.Width / 2d).ToString("0.###", CultureInfo.InvariantCulture));
        Write("ReferenceY", (rect.Y + rect.Height / 2d).ToString("0.###", CultureInfo.InvariantCulture));
        Write("ContrastThreshold", template.ContrastThreshold.ToString("0.###", CultureInfo.InvariantCulture));
        Write("MinChainLength", template.MinChainLength.ToString(CultureInfo.InvariantCulture));
        Write("FeatureSpacing", template.Spacing.ToString("0.###", CultureInfo.InvariantCulture));
        Write("MaxFeatures", template.MaxFeatures.ToString(CultureInfo.InvariantCulture));
        Write("LearnMode", LearnModeBox.SelectedIndex == 1 ? "手动" : "自动");
        Write("MatchMode", MatchModeBox.SelectedIndex == 1 ? "多模板" : "单模板");
        Write("TemplateGroup", string.Join("\n", _templates));
        Write("MaskRegions", ContourTemplateLearner.FormatMasks(MasksRelativeTo(rect)));
        _node.NotifyChanged();
    }

    private void ApplySettings()
    {
        var rect = _hasImage ? ClampRect(_roiBounds) : System.Windows.Rect.Empty;

        Write("TemplatePath", TemplatePathBox.Text.Trim());
        Write("MatchMode", MatchModeBox.SelectedIndex == 1 ? "多模板" : "单模板");
        Write("TemplateGroup", string.Join("\n", _templates));
        Write("LearnMode", LearnModeBox.SelectedIndex == 1 ? "手动" : "自动");
        Write("ContrastThreshold", ParseDouble(ContrastBox.Text, 60).ToString("0.###", CultureInfo.InvariantCulture));
        Write("MinChainLength", ((int)ParseDouble(ChainBox.Text, 12)).ToString(CultureInfo.InvariantCulture));
        Write("FeatureSpacing", Math.Max(1, ParseDouble(SpacingBox.Text, 4)).ToString("0.###", CultureInfo.InvariantCulture));
        Write("MaxFeatures", ((int)ParseDouble(MaxFeaturesBox.Text, 80)).ToString(CultureInfo.InvariantCulture));
        Write("MaskRegions", ContourTemplateLearner.FormatMasks(MasksRelativeTo(rect)));

        if (!string.IsNullOrWhiteSpace(_selectedTemplatePath))
        {
            SaveDrawingState(_selectedTemplatePath);
        }

        if (_hasImage)
        {
            Write("RoiEnabled", _roiEnabled || RoiEnabledBox.IsChecked == true ? "true" : "false");
            Write("RoiShape", RoiSupport.ToShapeText(_roiShape));
            Write("RoiX", ((int)Math.Round(rect.X)).ToString(CultureInfo.InvariantCulture));
            Write("RoiY", ((int)Math.Round(rect.Y)).ToString(CultureInfo.InvariantCulture));
            Write("RoiWidth", ((int)Math.Round(rect.Width)).ToString(CultureInfo.InvariantCulture));
            Write("RoiHeight", ((int)Math.Round(rect.Height)).ToString(CultureInfo.InvariantCulture));
            Write("RoiCenterX", ((int)Math.Round(_roiCenter.X)).ToString(CultureInfo.InvariantCulture));
            Write("RoiCenterY", ((int)Math.Round(_roiCenter.Y)).ToString(CultureInfo.InvariantCulture));
            Write("RoiRadius", ((int)Math.Round(_roiRadius)).ToString(CultureInfo.InvariantCulture));

            if (_roiShape == RoiShape.Polygon && _roiPoints.Count >= 3)
            {
                Write("RoiPoints", string.Join(";", _roiPoints.Select(p =>
                    $"{(int)Math.Round(p.X)},{((int)Math.Round(p.Y)).ToString(CultureInfo.InvariantCulture)}")));
            }
            else
            {
                Write("RoiPoints", string.Empty);
            }
        }

        _node.NotifyChanged();
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        ApplySettings();
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Write(string key, string value)
    {
        var parameter = _node.Parameters.FirstOrDefault(p =>
            string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (parameter is not null)
        {
            parameter.Value = value;
            return;
        }

        // 该窗口被所有模板类节点共用；轮廓学习参数只写回声明过这些参数的节点，
        // 避免模板匹配、有无检测等节点被写入用不到的隐藏参数。
        if (_node.Type.Parameters.Any(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)))
        {
            _node.Model.Parameters[key] = value;
        }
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

    private System.Windows.Rect ClampRect(System.Windows.Rect rect)
    {
        if (!_hasImage || rect.IsEmpty)
        {
            return System.Windows.Rect.Empty;
        }

        var normalized = Normalize(rect);
        var left = Math.Clamp(normalized.X, 0, Math.Max(0, _imageWidth - 1));
        var top = Math.Clamp(normalized.Y, 0, Math.Max(0, _imageHeight - 1));
        var right = Math.Clamp(normalized.X + normalized.Width, 0, _imageWidth);
        var bottom = Math.Clamp(normalized.Y + normalized.Height, 0, _imageHeight);
        return new System.Windows.Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private static System.Windows.Rect Normalize(System.Windows.Rect rect)
    {
        var left = Math.Min(rect.X, rect.X + rect.Width);
        var top = Math.Min(rect.Y, rect.Y + rect.Height);
        return new System.Windows.Rect(left, top, Math.Abs(rect.Width), Math.Abs(rect.Height));
    }

    private static System.Windows.Rect CircleBounds(System.Windows.Point center, double radius)
    {
        var r = Math.Max(0, radius);
        return new System.Windows.Rect(center.X - r, center.Y - r, r * 2, r * 2);
    }

    private static System.Windows.Rect BoundsOfPoints(IReadOnlyList<System.Windows.Point> points)
    {
        if (points.Count == 0)
        {
            return System.Windows.Rect.Empty;
        }

        var left = points.Min(p => p.X);
        var top = points.Min(p => p.Y);
        var right = points.Max(p => p.X);
        var bottom = points.Max(p => p.Y);
        return new System.Windows.Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private static double Distance(System.Windows.Point a, System.Windows.Point b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double ParseDouble(string? text, double fallback)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
}
