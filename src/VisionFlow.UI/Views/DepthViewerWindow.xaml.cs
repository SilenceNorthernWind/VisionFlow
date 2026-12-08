using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Models;
using VisionFlow.UI.Imaging;

namespace VisionFlow.UI.Views;

/// <summary>
/// 3D 深度图查看器：左侧为 WPF 原生 Viewport3D 点云/网格，右侧为深度融合图
/// （伪彩/灰度/浓淡）、灰度窗口、剖面曲线与基准值。支持导入多张 TIF 并切换。
/// </summary>
public partial class DepthViewerWindow : Window
{
    private DepthSnapshot _depth;
    private readonly ObservableCollection<DepthEntry> _entries = new();
    private readonly double _defaultXResolution;
    private readonly double _defaultYResolution;
    private readonly double _defaultZResolution;
    private readonly int _defaultDatum;

    private double _yaw = -35;
    private double _pitch = 32;
    private double _distance = 300;
    private double _baseDistance = 300;
    private Point3D _target;

    private bool _rotating;
    private bool _panning;
    private bool _switching;
    private Point _lastMouse;
    private int _currentRow;
    private int _currentColumn;
    private int _standardValue = 32768;
    private int _lowGray;
    private int _highGray = 65535;
    private bool _ready;

    public DepthViewerWindow(IDepthPayload depth, string title)
    {
        ArgumentNullException.ThrowIfNull(depth);
        _depth = depth is DepthSnapshot snapshot ? snapshot : DepthSnapshot.From(depth);

        InitializeComponent();

        Title = $"3D 深度图查看器 - {title}";
        _defaultXResolution = _depth.XResolution;
        _defaultYResolution = _depth.YResolution;
        _defaultZResolution = _depth.ZResolution;
        _defaultDatum = _depth.Datum;

        _entries.Add(new DepthEntry { DisplayName = title, Depth = _depth });
        DepthListBox.ItemsSource = _entries;
        DepthListBox.SelectedIndex = 0;

        ApplyDepth(_depth, title, resetView: true);
    }

    /// <summary>切换到指定深度图：刷新统计、场景、融合图与剖面，并可重置视角。</summary>
    private void ApplyDepth(DepthSnapshot depth, string title, bool resetView)
    {
        _depth = depth;
        _ready = false;

        TitleText.Text = title;
        SubtitleText.Text = depth.ToString();

        _standardValue = Math.Clamp(depth.Datum, 0, 65535);
        StandardValueSlider.Value = _standardValue;
        StandardValueText.Text = _standardValue.ToString(CultureInfo.InvariantCulture);

        var statistics = DepthImage.GetStatistics(depth);
        _lowGray = Math.Clamp(statistics.Min, 0, 65535);
        _highGray = statistics.Max > statistics.Min ? Math.Clamp(statistics.Max, 0, 65535) : 65535;

        LowGraySlider.Value = _lowGray;
        HighGraySlider.Value = _highGray;
        GrayRangeText.Text = $"{_lowGray} – {_highGray}";

        _currentRow = depth.Height / 2;
        _currentColumn = depth.Width / 2;

        SummaryText.Text = BuildSummary(statistics);

        BuildScene();
        if (resetView)
        {
            ResetView();
        }

        RefreshImage();
        RefreshProfile();

        _ready = true;
    }

    private void OnDepthSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _switching || DepthListBox.SelectedItem is not DepthEntry entry)
        {
            return;
        }

        _switching = true;
        try
        {
            ApplyDepth(entry.Depth, entry.DisplayName, resetView: true);
        }
        finally
        {
            _switching = false;
        }
    }

    private void OnImportDepthClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入深度图",
            Filter = "深度图 (*.tif;*.tiff;*.png)|*.tif;*.tiff;*.png|所有文件 (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var failures = new List<string>();
        DepthEntry? last = null;

        foreach (var path in dialog.FileNames)
        {
            try
            {
                if (!DepthImage.TryLoad(path, out var snapshot, out var error) || snapshot is null)
                {
                    failures.Add($"{System.IO.Path.GetFileName(path)}：{error ?? "读取失败"}");
                    continue;
                }

                var depth = new DepthSnapshot(
                    snapshot.Data,
                    snapshot.Width,
                    snapshot.Height,
                    _defaultXResolution,
                    _defaultYResolution,
                    _defaultZResolution,
                    _defaultDatum);

                var entry = new DepthEntry
                {
                    DisplayName = System.IO.Path.GetFileNameWithoutExtension(path),
                    Depth = depth,
                    Path = path
                };

                _entries.Add(entry);
                last = entry;
            }
            catch (Exception ex)
            {
                failures.Add($"{System.IO.Path.GetFileName(path)}：{ex.Message}");
            }
        }

        if (last is not null)
        {
            DepthListBox.SelectedItem = last;
            DepthListBox.ScrollIntoView(last);
        }

        if (failures.Count > 0)
        {
            MessageBox.Show(this,
                string.Join(Environment.NewLine, failures),
                "导入深度图",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnRemoveDepthClick(object sender, RoutedEventArgs e)
    {
        if (DepthListBox.SelectedItem is not DepthEntry entry || _entries.Count <= 1)
        {
            return;
        }

        var index = _entries.IndexOf(entry);
        _entries.Remove(entry);
        DepthListBox.SelectedIndex = Math.Min(index, _entries.Count - 1);
    }

    private static string BuildSummary((int Min, int Max, double Mean, int Valid, int Zero) statistics)
        => $"尺寸 {statistics.Valid + statistics.Zero} 像素 · 灰度 {statistics.Min}–{statistics.Max} · 均值 {statistics.Mean:0.##} · 有效 {statistics.Valid} · 空值 {statistics.Zero}";

    // ---------- 3D 场景 ----------

    private void BuildScene()
    {
        var step = DepthMeshBuilder.SuggestStep(_depth.Width, _depth.Height, 3);
        var (points, valid, columns, rows) = DepthMeshBuilder.BuildSampledPoints(_depth, step);

        double minZ = double.MaxValue, maxZ = double.MinValue, minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        for (var i = 0; i < points.Length; i++)
        {
            if (!valid[i]) continue;

            var point = points[i];
            if (point.Z < minZ) minZ = point.Z;
            if (point.Z > maxZ) maxZ = point.Z;
            if (point.X < minX) minX = point.X;
            if (point.X > maxX) maxX = point.X;
            if (point.Y < minY) minY = point.Y;
            if (point.Y > maxY) maxY = point.Y;
        }

        if (points.Length == 0 || minZ > maxZ)
        {
            minZ = maxZ = 0;
            minX = maxX = minY = maxY = 0;
        }

        _target = new Point3D((minX + maxX) / 2, (minY + maxY) / 2, (minZ + maxZ) / 2);

        var sizeX = Math.Max(1, maxX - minX);
        var sizeY = Math.Max(1, maxY - minY);
        var sizeZ = Math.Max(1, maxZ - minZ);
        _distance = Math.Max(sizeX, Math.Max(sizeY, sizeZ)) * 1.8;
        _baseDistance = _distance;
        Camera.FarPlaneDistance = _distance * 20;

        // 过滤掉远离主体的背景三角面，避免背景平面遮挡细节。
        var lowest = minZ + sizeZ * 0.02;

        var (positions, normals, indices) = DepthMeshBuilder.BuildMesh(points, valid, columns, rows, lowest, null);

        var group = new Model3DGroup();

        group.Children.Add(new AmbientLight(Color.FromRgb(96, 96, 96)));
        group.Children.Add(new DirectionalLight(Colors.White, new Vector3D(-0.35, 0.5, -0.75)));
        group.Children.Add(new DirectionalLight(Color.FromRgb(80, 84, 96), new Vector3D(0.6, -0.6, -0.4)));

        if (positions.Count > 0)
        {
            var geometry = new MeshGeometry3D
            {
                Positions = positions,
                Normals = normals,
                TriangleIndices = indices
            };

            var brush = new SolidColorBrush(Color.FromRgb(230, 230, 230));
            brush.Freeze();
            var material = new DiffuseMaterial(brush);
            material.Freeze();

            var model = new GeometryModel3D(geometry, material) { BackMaterial = material };
            group.Children.Add(model);

            CloudInfoText.Text = $"{positions.Count:N0} 顶点 · {indices.Count / 3:N0} 三角面 · 步长 {step}";
        }
        else
        {
            CloudInfoText.Text = $"无可显示网格 · {valid.Count(v => v):N0} 有效点";
        }

        // 包围盒辅助定位：用极窄的四边形带近似线框（Viewport3D 无线段图元）。
        var thickness = Math.Max(sizeX, Math.Max(sizeY, sizeZ)) * 0.0025;
        group.Children.Add(BuildWireBox(
            new Rect3D(Math.Min(minX, maxX), Math.Min(minY, maxY), Math.Min(minZ, maxZ), sizeX, sizeY, sizeZ),
            thickness, Color.FromRgb(70, 110, 150)));

        var root = new ModelVisual3D { Content = group };
        SceneRoot.Children.Clear();
        SceneRoot.Children.Add(root);
    }

    private static IEnumerable<(Point3D A, Point3D B)> BoxEdges(Rect3D rect)
    {
        var x0 = rect.X; var y0 = rect.Y; var z0 = rect.Z;
        var x1 = rect.X + rect.SizeX; var y1 = rect.Y + rect.SizeY; var z1 = rect.Z + rect.SizeZ;

        yield return (new Point3D(x0, y0, z0), new Point3D(x1, y0, z0));
        yield return (new Point3D(x1, y0, z0), new Point3D(x1, y1, z0));
        yield return (new Point3D(x1, y1, z0), new Point3D(x0, y1, z0));
        yield return (new Point3D(x0, y1, z0), new Point3D(x0, y0, z0));

        yield return (new Point3D(x0, y0, z1), new Point3D(x1, y0, z1));
        yield return (new Point3D(x1, y0, z1), new Point3D(x1, y1, z1));
        yield return (new Point3D(x1, y1, z1), new Point3D(x0, y1, z1));
        yield return (new Point3D(x0, y1, z1), new Point3D(x0, y0, z1));

        yield return (new Point3D(x0, y0, z0), new Point3D(x0, y0, z1));
        yield return (new Point3D(x1, y0, z0), new Point3D(x1, y0, z1));
        yield return (new Point3D(x1, y1, z0), new Point3D(x1, y1, z1));
        yield return (new Point3D(x0, y1, z0), new Point3D(x0, y1, z1));
    }

    /// <summary>把每条边扩成两个互相垂直的薄片，近似 3D 线框。</summary>
    private static GeometryModel3D BuildWireBox(Rect3D rect, double thickness, Color color)
    {
        var positions = new Point3DCollection();
        var indices = new Int32Collection();
        var half = Math.Max(thickness, 0.0005);

        foreach (var (a, b) in BoxEdges(rect))
        {
            AddQuad(positions, indices, a, b, new Vector3D(half, 0, 0));
            AddQuad(positions, indices, a, b, new Vector3D(0, half, 0));
            AddQuad(positions, indices, a, b, new Vector3D(0, 0, half));
        }

        var geometry = new MeshGeometry3D { Positions = positions, TriangleIndices = indices };
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var material = new DiffuseMaterial(brush);
        material.Freeze();

        return new GeometryModel3D(geometry, material) { BackMaterial = material };
    }

    private static void AddQuad(Point3DCollection positions, Int32Collection indices, Point3D a, Point3D b, Vector3D offset)
    {
        var index = positions.Count;
        positions.Add(a - offset);
        positions.Add(b - offset);
        positions.Add(b + offset);
        positions.Add(a + offset);

        indices.Add(index);
        indices.Add(index + 1);
        indices.Add(index + 2);
        indices.Add(index);
        indices.Add(index + 2);
        indices.Add(index + 3);
    }

    private void UpdateCamera()
    {
        var pitchRad = _pitch * Math.PI / 180.0;
        var yawRad = _yaw * Math.PI / 180.0;

        var cosPitch = Math.Cos(pitchRad);
        var sinPitch = Math.Sin(pitchRad);
        var cosYaw = Math.Cos(yawRad);
        var sinYaw = Math.Sin(yawRad);

        var position = new Point3D(
            _target.X + _distance * cosPitch * sinYaw,
            _target.Y - _distance * cosPitch * cosYaw,
            _target.Z + _distance * sinPitch);

        Camera.Position = position;
        Camera.LookDirection = _target - position;
        Camera.UpDirection = new Vector3D(-sinPitch * sinYaw, sinPitch * cosYaw, cosPitch);
        Camera.FarPlaneDistance = Math.Max(1000, _distance * 20);

        DrawAxisIndicator();
    }

    private void ResetView()
    {
        _yaw = -35;
        _pitch = 32;
        _distance = _baseDistance;
        UpdateCamera();
    }

    private void DrawAxisIndicator()
    {
        AxisCanvas.Children.Clear();

        var center = new Point(37, 37);
        var look = Camera.LookDirection;
        look.Normalize();
        var up = Camera.UpDirection;
        up.Normalize();
        var right = Vector3D.CrossProduct(look, up);
        right.Normalize();

        DrawAxis(new Vector3D(1, 0, 0), "X", Color.FromRgb(239, 83, 80));
        DrawAxis(new Vector3D(0, 1, 0), "Y", Color.FromRgb(102, 187, 106));
        DrawAxis(new Vector3D(0, 0, 1), "Z", Color.FromRgb(66, 165, 245));

        void DrawAxis(Vector3D axis, string label, Color color)
        {
            var sx = Vector3D.DotProduct(axis, right) * 26;
            var sy = -Vector3D.DotProduct(axis, up) * 26;

            var line = new Line
            {
                X1 = center.X,
                Y1 = center.Y,
                X2 = center.X + sx,
                Y2 = center.Y + sy,
                Stroke = new SolidColorBrush(color),
                StrokeThickness = 1.8
            };

            var text = new TextBlock
            {
                Text = label,
                FontSize = 9,
                Foreground = new SolidColorBrush(color)
            };

            Canvas.SetLeft(text, center.X + sx * 1.25 - 3);
            Canvas.SetTop(text, center.Y + sy * 1.25 - 7);

            AxisCanvas.Children.Add(line);
            AxisCanvas.Children.Add(text);
        }
    }

    private void OnViewportMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _rotating = true;
        _lastMouse = e.GetPosition(Viewport);
        Viewport.CaptureMouse();
    }

    private void OnViewportMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _rotating = false;
        Viewport.ReleaseMouseCapture();
    }

    private void OnViewportMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _panning = true;
        _lastMouse = e.GetPosition(Viewport);
        Viewport.CaptureMouse();
    }

    private void OnViewportMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        _panning = false;
        Viewport.ReleaseMouseCapture();
    }

    private void OnViewportMouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(Viewport);
        CursorInfoText.Text = $"屏幕 {position.X:0} , {position.Y:0}";

        if (_rotating)
        {
            var dx = position.X - _lastMouse.X;
            var dy = position.Y - _lastMouse.Y;
            _lastMouse = position;

            _yaw += dx * 0.4;
            _pitch = Math.Clamp(_pitch + dy * 0.35, -89.5, 89.5);
            UpdateCamera();
            return;
        }

        if (_panning)
        {
            var dx = position.X - _lastMouse.X;
            var dy = position.Y - _lastMouse.Y;
            _lastMouse = position;

            var look = Camera.LookDirection;
            look.Normalize();
            var right = Vector3D.CrossProduct(look, Camera.UpDirection);
            right.Normalize();
            var up = Vector3D.CrossProduct(right, look);
            up.Normalize();

            var scale = _distance / 900.0;
            var offset = right * (-dx * scale) + up * (dy * scale);
            _target = new Point3D(_target.X + offset.X, _target.Y + offset.Y, _target.Z + offset.Z);
            UpdateCamera();
            return;
        }

        UpdateModelPosition(position);
    }

    private void UpdateModelPosition(Point position)
    {
        var result = VisualTreeHelper.HitTest(Viewport, position) as RayMeshGeometry3DHitTestResult;
        if (result is null)
        {
            ModelPositionText.Text = "X — Y — Z —";
            return;
        }

        var point = result.PointHit;
        ModelPositionText.Text = string.Create(CultureInfo.InvariantCulture,
            $"X {point.X:0.###}  Y {point.Y:0.###}  Z {point.Z:0.###}");
    }

    private void OnViewportMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var factor = e.Delta > 0 ? 0.88 : 1.12;
        _distance = Math.Clamp(_distance * factor, 1, 10_000_000);
        UpdateCamera();
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0)
        {
            return;
        }

        Camera.FieldOfView = 45;
    }

    private void OnResetViewClick(object sender, RoutedEventArgs e)
    {
        ResetView();
    }

    private void OnTopViewClick(object sender, RoutedEventArgs e)
    {
        _yaw = 0;
        _pitch = 88;
        UpdateCamera();
    }

    private void OnFrontViewClick(object sender, RoutedEventArgs e)
    {
        _yaw = 0;
        _pitch = 6;
        UpdateCamera();
    }

    // ---------- 深度融合图 ----------

    private void OnImageTypeChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        RefreshImage();
    }

    private void OnGrayRangeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready)
        {
            return;
        }

        _lowGray = (int)Math.Round(LowGraySlider.Value);
        _highGray = (int)Math.Round(HighGraySlider.Value);
        if (_highGray <= _lowGray)
        {
            _highGray = Math.Min(65535, _lowGray + 1);
        }

        GrayRangeText.Text = $"{_lowGray} – {_highGray}";
        RefreshImage();
    }

    private void OnStandardValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready)
        {
            return;
        }

        _standardValue = (int)Math.Round(StandardValueSlider.Value);
        StandardValueText.Text = _standardValue.ToString(CultureInfo.InvariantCulture);
        RefreshProfile();
    }

    private void RefreshImage()
    {
        BitmapSource? source = null;
        var mode = ImageTypeCombo.SelectedIndex;

        if (mode == 1)
        {
            var gray = DepthImage.ToGrayBytes(_depth, (ushort)_lowGray, (ushort)_highGray);
            source = BitmapSource.Create(_depth.Width, _depth.Height, 96, 96,
                PixelFormats.Gray8, null, gray, _depth.Width);
        }
        else if (mode == 2)
        {
            var shaded = DepthImage.ToShadedBytes(_depth, (ushort)_lowGray, (ushort)_highGray);
            source = BitmapSource.Create(_depth.Width, _depth.Height, 96, 96,
                PixelFormats.Gray8, null, shaded, _depth.Width);
        }
        else
        {
            var color = DepthImage.ToPseudoColorBytes(_depth, (ushort)_lowGray, (ushort)_highGray);
            source = BitmapSource.Create(_depth.Width, _depth.Height, 96, 96,
                PixelFormats.Bgr24, null, color, _depth.Width * 3);
        }

        if (source is not null)
        {
            source.Freeze();
            FusionImage.Source = source;
        }

        UpdateCrosshair();
        UpdateStatus();
    }

    private void OnFusionImageMouseMove(object sender, MouseEventArgs e)
    {
        if (FusionImage.Source is null)
        {
            return;
        }

        var position = e.GetPosition(FusionImage);
        var elementWidth = FusionImage.ActualWidth;
        var elementHeight = FusionImage.ActualHeight;
        if (elementWidth <= 0 || elementHeight <= 0)
        {
            return;
        }

        var imageWidth = _depth.Width;
        var imageHeight = _depth.Height;
        var scale = Math.Min(elementWidth / imageWidth, elementHeight / imageHeight);
        var renderWidth = imageWidth * scale;
        var renderHeight = imageHeight * scale;
        var offsetX = (elementWidth - renderWidth) / 2;
        var offsetY = (elementHeight - renderHeight) / 2;

        var x = (int)Math.Floor((position.X - offsetX) / scale);
        var y = (int)Math.Floor((position.Y - offsetY) / scale);
        if (x < 0 || y < 0 || x >= imageWidth || y >= imageHeight)
        {
            return;
        }

        _currentColumn = x;
        _currentRow = y;

        UpdateCrosshair();
        UpdateStatus();
        RefreshProfile();
    }

    private void OnFusionImageMouseLeave(object sender, MouseEventArgs e)
    {
        VerticalLine.Visibility = Visibility.Collapsed;
        HorizontalLine.Visibility = Visibility.Collapsed;
    }

    private void UpdateCrosshair()
    {
        if (FusionImage.Source is null)
        {
            return;
        }

        var elementWidth = FusionImage.ActualWidth;
        var elementHeight = FusionImage.ActualHeight;
        if (elementWidth <= 0 || elementHeight <= 0)
        {
            return;
        }

        var scale = Math.Min(elementWidth / _depth.Width, elementHeight / _depth.Height);
        var offsetX = (elementWidth - _depth.Width * scale) / 2;
        var offsetY = (elementHeight - _depth.Height * scale) / 2;

        var cx = offsetX + (_currentColumn + 0.5) * scale;
        var cy = offsetY + (_currentRow + 0.5) * scale;

        VerticalLine.X1 = cx;
        VerticalLine.X2 = cx;
        VerticalLine.Y1 = 0;
        VerticalLine.Y2 = elementHeight;

        HorizontalLine.X1 = 0;
        HorizontalLine.X2 = elementWidth;
        HorizontalLine.Y1 = cy;
        HorizontalLine.Y2 = cy;

        VerticalLine.Visibility = Visibility.Visible;
        HorizontalLine.Visibility = Visibility.Visible;
    }

    private void UpdateStatus()
    {
        var gray = _depth.GetPixel(_currentColumn, _currentRow);
        var height = (gray - _standardValue) * _depth.ZResolution;

        StatusText.Text = string.Create(CultureInfo.InvariantCulture,
            $"X {_currentColumn}  Y {_currentRow}  灰度 {gray}  高度 {height:0.####} mm");
    }

    // ---------- 剖面曲线 ----------

    private void RefreshProfile()
    {
        var row = Math.Clamp(_currentRow, 0, _depth.Height - 1);
        var width = _depth.Width;
        var data = _depth.Data;

        var rowStart = row * width;
        double minValue = double.MaxValue;
        double maxValue = double.MinValue;
        for (var x = 0; x < width; x++)
        {
            var value = data[rowStart + x];
            if (value == 0) continue;
            if (value < minValue) minValue = value;
            if (value > maxValue) maxValue = value;
        }

        if (minValue > maxValue)
        {
            minValue = 0;
            maxValue = 1;
        }

        var canvasWidth = ProfileCanvas.ActualWidth;
        var canvasHeight = ProfileCanvas.ActualHeight;
        if (canvasWidth <= 0 || canvasHeight <= 0)
        {
            ProfileCanvas.SizeChanged -= OnProfileCanvasSizeChanged;
            ProfileCanvas.SizeChanged += OnProfileCanvasSizeChanged;
            return;
        }

        var span = Math.Max(1, maxValue - minValue);
        var polyline = new PointCollection(width);
        for (var x = 0; x < width; x++)
        {
            var value = data[rowStart + x];
            var normalized = (maxValue - value) / span;
            polyline.Add(new Point(
                width <= 1 ? 0 : x * canvasWidth / (width - 1),
                Math.Clamp(normalized, 0, 1) * canvasHeight));
        }

        ProfilePolyline.Points = polyline;

        var standardNormalized = (maxValue - _standardValue) / span;
        if (standardNormalized >= 0 && standardNormalized <= 1)
        {
            var y = standardNormalized * canvasHeight;
            ProfileBaseline.X1 = 0;
            ProfileBaseline.X2 = canvasWidth;
            ProfileBaseline.Y1 = y;
            ProfileBaseline.Y2 = y;
            ProfileBaseline.Visibility = Visibility.Visible;
        }
        else
        {
            ProfileBaseline.Visibility = Visibility.Collapsed;
        }

        var current = data[rowStart + Math.Clamp(_currentColumn, 0, width - 1)];
        ProfileInfoText.Text = string.Create(CultureInfo.InvariantCulture,
            $"行 {row} · 列 {_currentColumn} · {current - _standardValue} 级");
    }

    private void OnProfileCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RefreshProfile();

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>已导入的深度图条目。</summary>
    private sealed class DepthEntry
    {
        public string DisplayName { get; init; } = string.Empty;

        public DepthSnapshot Depth { get; init; } = null!;

        public string? Path { get; init; }

        public override string ToString() => DisplayName;
    }
}
