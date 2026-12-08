using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Algorithms.Nodes;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

/// <summary>
/// 多点标定编辑窗口：把节点属性面板中的模式、工位点、自动采集等参数集中到一处，
/// 并提供一个采集进度表。自动采集的点位由节点运行时写入 Samples 参数，这里只做查看与微调。
/// </summary>
public partial class MultiPointCalibrationWindow : Window
{
    private enum CalibrationKind
    {
        MultiPoint,
        Scale,
        HandEye,
        Calibration
    }

    private readonly NodeViewModel _node;
    private readonly ObservableCollection<CalibrationRow> _rows = new();
    private readonly CalibrationKind _kind;
    private readonly bool _ready;

    private int _expected = 9;
    private bool _auto;
    private bool _loading;
    private int _imageWidth;
    private int _imageHeight;
    private bool _hasImage;

    public MultiPointCalibrationWindow(NodeViewModel node)
    {
        InitializeComponent();
        _node = node;
        _kind = ResolveKind(node.TypeKey);

        RowsGrid.ItemsSource = _rows;
        ConfigureLayout();

        LoadImage(node.OriginalBitmap ?? node.PreviewBitmap);

        _loading = true;
        switch (_kind)
        {
            case CalibrationKind.Scale:
                LoadScale();
                break;
            case CalibrationKind.HandEye:
                LoadHandEye();
                break;
            case CalibrationKind.Calibration:
                LoadCalibration();
                break;
            default:
                LoadMultiPoint();
                break;
        }

        _loading = false;
        _ready = true;

        UpdateSummary();
        RenderPoints();
    }

    private static CalibrationKind ResolveKind(string? typeKey)
        => typeKey?.Trim().ToLowerInvariant() switch
        {
            "vision.scale" => CalibrationKind.Scale,
            "vision.handeye" => CalibrationKind.HandEye,
            "vision.calibration" => CalibrationKind.Calibration,
            _ => CalibrationKind.MultiPoint
        };

    private void ConfigureLayout()
    {
        var label = _kind switch
        {
            CalibrationKind.Scale => "尺寸标定",
            CalibrationKind.HandEye => "手眼标定",
            CalibrationKind.Calibration => "标定与位姿",
            _ => "多点标定"
        };

        Title = label;
        TitleText.Text = $"{_node.Name} · {label}";
        HintText.Text = _kind switch
        {
            CalibrationKind.Scale =>
                "尺寸标定：实际长度 ÷ 已知像素长度得到像素当量。填写像素测量值可实时预览换算结果；运行时优先使用 Value 输入。",
            CalibrationKind.HandEye =>
                "手眼标定：每行填写“图像X, 图像Y, 机器人X, 机器人Y”，至少 2 组、建议 4 组以上并覆盖工作范围。勾选“采集”的行参与拟合。",
            CalibrationKind.Calibration =>
                "标定与位姿：每行填写“图像X, 图像Y, 工位X, 工位Y”，选择解算模式后输出位姿与残差。勾选“采集”的行参与解算。",
            _ => "勾选“绘制标定点（自动采集）”后，每运行一次节点就从上游轮廓匹配/ROI 结果采集一组图像点与角度；采集到 9/12 组后自动解算矩阵。不勾选时使用下表手工填写的对应点。"
        };

        MultiPointSettings.Visibility = _kind == CalibrationKind.MultiPoint ? Visibility.Visible : Visibility.Collapsed;
        ScaleSettings.Visibility = _kind == CalibrationKind.Scale ? Visibility.Visible : Visibility.Collapsed;
        HandEyeSettings.Visibility = _kind == CalibrationKind.HandEye ? Visibility.Visible : Visibility.Collapsed;
        CalibrationSettings.Visibility = _kind == CalibrationKind.Calibration ? Visibility.Visible : Visibility.Collapsed;

        var showTable = _kind != CalibrationKind.Scale;
        RowsGrid.Visibility = showTable ? Visibility.Visible : Visibility.Collapsed;
        ScalePreviewPanel.Visibility = showTable ? Visibility.Collapsed : Visibility.Visible;
        CapturedColumn.Visibility = showTable ? Visibility.Visible : Visibility.Collapsed;

        var showAngles = _kind == CalibrationKind.MultiPoint;
        StationAngleColumn.Visibility = showAngles ? Visibility.Visible : Visibility.Collapsed;
        ImageAngleColumn.Visibility = showAngles ? Visibility.Visible : Visibility.Collapsed;

        StationXColumn.Header = _kind == CalibrationKind.HandEye ? "机器人 X" : "工位 X";
        StationYColumn.Header = _kind == CalibrationKind.HandEye ? "机器人 Y" : "工位 Y";

        TableTitleText.Text = _kind switch
        {
            CalibrationKind.HandEye => "图像 → 机器人对应点",
            CalibrationKind.Calibration => "图像 → 工位对应点",
            _ => "标定点表"
        };

        RegenerateButton.Visibility = _kind == CalibrationKind.MultiPoint ? Visibility.Visible : Visibility.Collapsed;
        ClearSamplesButton.Visibility = _kind == CalibrationKind.Scale ? Visibility.Collapsed : Visibility.Visible;
        ClearSamplesButton.Content = _kind == CalibrationKind.MultiPoint ? "清空采集" : "清空对应点";

        FooterHintText.Text = _kind switch
        {
            CalibrationKind.Scale =>
                "提示：像素当量 = 实际长度 ÷ 已知像素长度。运行时优先使用 Value 输入，未接线时使用“像素测量值”；结果超出上下限时 Passed 输出 0。",
            CalibrationKind.HandEye =>
                "提示：勾选“采集”的行参与拟合，至少 2 组、建议 4 组以上并覆盖工作范围。修改数值后下方会即时刷新尺度、角度与残差。",
            CalibrationKind.Calibration =>
                "提示：勾选“采集”的行参与解算；平移至少 1 组、相似变换至少 2 组、仿射至少 3 组且不共线。勾选“写入位置修正”后下游 ROI/卡尺会跟随位姿移动。",
            _ => "提示：自动采集时，工位点按序号与图像点一一对应；采集进度会保存在节点参数中，重新打开工作流仍可继续。重新生成工位点会覆盖当前表格中的工位坐标。"
        };
    }

    private void LoadMultiPoint()
    {
        var mode = GetText(MultiPointCalibrationNode.ModeKey, "九点");
        _expected = MultiPointCalibrationNode.ExpectedCount(mode);
        _auto = IsTrue(GetText(MultiPointCalibrationNode.AutoCaptureKey, "false"));

        SelectComboItem(ModeBox, mode);
        AutoCaptureBox.IsChecked = _auto;
        SelectComboItem(SourceBox, GetText(MultiPointCalibrationNode.AutoSourceKey, "自动"));
        UnitBox.Text = GetText(MultiPointCalibrationNode.UnitKey, "mm");
        MaxRmseBox.Text = GetText(MultiPointCalibrationNode.MaxRmseKey, "0.5");
        SaveMatrixBox.IsChecked = IsTrue(GetText(MultiPointCalibrationNode.SaveMatrixKey, "true"));
        MatrixPathBox.Text = GetText(MultiPointCalibrationNode.MatrixPathKey, string.Empty);

        BuildRowsFromParameters();
    }

    private void LoadScale()
    {
        ScalePixelBox.Text = GetText("PixelLength", "100");
        ScaleRealBox.Text = GetText("RealLength", "10");
        ScaleUnitBox.Text = GetText("Unit", "mm");
        ScaleInputBox.Text = GetText("InputValue", "0");
        ScaleMinBox.Text = GetText("MinValue", "-1000000");
        ScaleMaxBox.Text = GetText("MaxValue", "1000000");
        UpdateScalePreview();
    }

    private void LoadHandEye()
    {
        var points = ParseQuadLines(GetText("Points", string.Empty));
        _expected = Math.Max(4, points.Count);
        BuildRows(points, _expected);

        HandEyeTestXBox.Text = GetText("TestX", "0");
        HandEyeTestYBox.Text = GetText("TestY", "0");
        HandEyeAngleBox.Text = GetText("AngleOffset", "0");
        HandEyeMaxRmseBox.Text = GetText("MaxRMSE", "5");
        UpdateSummary();
    }

    private void LoadCalibration()
    {
        var pairs = CalibrationMatrix.ParsePairs(GetText("Pairs", string.Empty));
        _expected = Math.Max(3, pairs.Count);
        BuildRows(
            pairs.Select(p => (p.ImageX, p.ImageY, p.StationX, p.StationY)).ToList(),
            _expected);

        SelectComboItem(CalibrationModeBox, GetText("Mode", "相似变换"));
        ApplyToDownstreamBox.IsChecked = IsTrue(GetText("ApplyToDownstream", "true"));
        CalibrationMaxRmseBox.Text = GetText("MaxRmse", "2");
        CalibrationUnitBox.Text = GetText("Unit", "px");
    }

    private void BuildRows(
        IReadOnlyList<(double ImageX, double ImageY, double StationX, double StationY)> pairs,
        int minimum)
    {
        _rows.Clear();
        var count = Math.Max(minimum, pairs.Count);

        for (var i = 0; i < count; i++)
        {
            var has = i < pairs.Count;
            AddRow(new CalibrationRow
            {
                Index = i + 1,
                Captured = has,
                ImageX = has ? pairs[i].ImageX : 0,
                ImageY = has ? pairs[i].ImageY : 0,
                StationX = has ? pairs[i].StationX : 0,
                StationY = has ? pairs[i].StationY : 0
            });
        }
    }

    private void AddRow(CalibrationRow row)
    {
        row.PropertyChanged += OnRowPropertyChanged;
        _rows.Add(row);
    }

    private static List<(double ImageX, double ImageY, double StationX, double StationY)> ParseQuadLines(string text)
    {
        var result = new List<(double, double, double, double)>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var raw in text.Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Trim().Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
            {
                continue;
            }

            if (TryParse(parts[0], out var ix)
                && TryParse(parts[1], out var iy)
                && TryParse(parts[2], out var sx)
                && TryParse(parts[3], out var sy))
            {
                result.Add((ix, iy, sx, sy));
            }
        }

        return result;
    }

    private void LoadImage(BitmapSource? image)
    {
        if (image is null)
        {
            _hasImage = false;
            ImageHost.Width = 640;
            ImageHost.Height = 480;
            PreviewImage.Visibility = Visibility.Collapsed;
            NoImageText.Visibility = Visibility.Visible;
            return;
        }

        _hasImage = true;
        _imageWidth = image.PixelWidth;
        _imageHeight = image.PixelHeight;
        PreviewImage.Source = image;
        ImageHost.Width = Math.Max(1, _imageWidth);
        ImageHost.Height = Math.Max(1, _imageHeight);
        NoImageText.Visibility = Visibility.Collapsed;
    }

    private void BuildRowsFromParameters()
    {
        var targets = ParseTargetLines(GetText(MultiPointCalibrationNode.TargetsKey, string.Empty));
        var samples = ParseSampleLines(GetText(MultiPointCalibrationNode.SamplesKey, string.Empty));
        var pairs = CalibrationMatrix.ParsePairs(GetText(MultiPointCalibrationNode.PairsKey, string.Empty));

        if (targets.Count < _expected)
        {
            targets = pairs.Count >= _expected
                ? pairs.Take(_expected)
                    .Select(p => (p.StationX, p.StationY, p.AngleDegrees))
                    .ToList()
                : BuildDefaultTargets(_expected);
        }

        // 手工模式兼容旧流程：Pairs 中已有的图像点直接视为已填写。
        if (!_auto && samples.Count == 0 && pairs.Count >= _expected)
        {
            samples = pairs.Take(_expected)
                .Select(p => (p.ImageX, p.ImageY, p.AngleDegrees))
                .ToList();
        }

        _rows.Clear();
        for (var i = 0; i < _expected; i++)
        {
            var target = i < targets.Count ? targets[i] : (0d, 0d, (double?)null);
            var row = new CalibrationRow
            {
                Index = i + 1,
                StationX = target.Item1,
                StationY = target.Item2,
                StationAngle = target.Item3 ?? 0,
                ImageX = i < samples.Count ? samples[i].ImageX : 0,
                ImageY = i < samples.Count ? samples[i].ImageY : 0,
                ImageAngle = i < samples.Count ? samples[i].AngleDegrees ?? 0 : 0,
                Captured = i < samples.Count
            };

            AddRow(row);
        }
    }

    private static List<(double StationX, double StationY, double? Angle)> ParseTargetLines(string text)
    {
        var result = new List<(double, double, double?)>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var raw in text.Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2
                || !TryParse(parts[0], out var sx)
                || !TryParse(parts[1], out var sy))
            {
                continue;
            }

            double? angle = parts.Length >= 3 && TryParse(parts[2], out var a) ? a : null;
            result.Add((sx, sy, angle));
        }

        return result;
    }

    private static List<(double ImageX, double ImageY, double? AngleDegrees)> ParseSampleLines(string text)
    {
        var result = new List<(double, double, double?)>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var raw in text.Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Trim().Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2
                || !TryParse(parts[0], out var x)
                || !TryParse(parts[1], out var y))
            {
                continue;
            }

            double? angle = parts.Length >= 3 && TryParse(parts[2], out var a) ? a : null;
            result.Add((x, y, angle));
        }

        return result;
    }

    private static List<(double StationX, double StationY, double? Angle)> BuildDefaultTargets(int count)
    {
        var result = new List<(double, double, double?)>
        {
            (0, 0, null), (100, 0, null), (200, 0, null),
            (0, 100, null), (100, 100, null), (200, 100, null),
            (0, 200, null), (100, 200, null), (200, 200, null)
        };

        if (count > 9)
        {
            result.Add((100, 100, -30));
            result.Add((100, 100, 0));
            result.Add((100, 100, 30));
        }

        return result.Take(count).ToList();
    }

    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loading || _kind != CalibrationKind.MultiPoint)
        {
            return;
        }

        var mode = (ModeBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "九点";
        var expected = MultiPointCalibrationNode.ExpectedCount(mode);
        if (expected == _expected)
        {
            return;
        }

        var defaults = BuildDefaultTargets(expected);
        var snapshot = _rows.ToList();
        _expected = expected;

        _loading = true;
        _rows.Clear();
        for (var i = 0; i < expected; i++)
        {
            CalibrationRow row;
            if (i < snapshot.Count)
            {
                row = snapshot[i];
                row.Index = i + 1;
            }
            else
            {
                var target = defaults[i];
                row = new CalibrationRow
                {
                    Index = i + 1,
                    StationX = target.StationX,
                    StationY = target.StationY,
                    StationAngle = target.Angle ?? 0
                };
                row.PropertyChanged += OnRowPropertyChanged;
            }

            _rows.Add(row);
        }

        _loading = false;
        UpdateSummary();
        RenderPoints();
    }

    private void OnAutoCaptureChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready || _loading || _kind != CalibrationKind.MultiPoint)
        {
            return;
        }

        var auto = AutoCaptureBox.IsChecked == true;
        if (auto == _auto)
        {
            return;
        }

        _auto = auto;

        if (auto)
        {
            // 从手工切换为自动：以节点中已保存的采集记录为准，避免把手工默认点当成已采集。
            var samples = ParseSampleLines(GetText(MultiPointCalibrationNode.SamplesKey, string.Empty));
            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                var has = i < samples.Count;
                row.Captured = has;
                row.ImageX = has ? samples[i].ImageX : 0;
                row.ImageY = has ? samples[i].ImageY : 0;
                row.ImageAngle = has ? samples[i].AngleDegrees ?? 0 : 0;
            }
        }

        UpdateSummary();
        RenderPoints();
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (e.PropertyName is nameof(CalibrationRow.Captured)
            or nameof(CalibrationRow.ImageX)
            or nameof(CalibrationRow.ImageY)
            or nameof(CalibrationRow.StationX)
            or nameof(CalibrationRow.StationY))
        {
            UpdateSummary();
            RenderPoints();
        }
    }

    private void OnRegenerateClick(object sender, RoutedEventArgs e)
    {
        if (_kind != CalibrationKind.MultiPoint)
        {
            return;
        }

        var defaults = BuildDefaultTargets(_expected);
        _loading = true;
        for (var i = 0; i < _rows.Count && i < defaults.Count; i++)
        {
            _rows[i].StationX = defaults[i].StationX;
            _rows[i].StationY = defaults[i].StationY;
            _rows[i].StationAngle = defaults[i].Angle ?? 0;
        }

        _loading = false;
        UpdateSummary();
        RenderPoints();
    }

    private void OnClearSamplesClick(object sender, RoutedEventArgs e)
    {
        if (_kind != CalibrationKind.MultiPoint)
        {
            // 非多点标定：直接重置为空白对应点表，避免遗留无效坐标。
            var minimum = _kind == CalibrationKind.HandEye ? 4 : 3;
            _loading = true;
            _expected = minimum;
            BuildRows(Array.Empty<(double, double, double, double)>(), minimum);
            _loading = false;
            UpdateSummary();
            RenderPoints();
            return;
        }

        _loading = true;
        foreach (var row in _rows)
        {
            row.Captured = false;
            row.ImageX = 0;
            row.ImageY = 0;
            row.ImageAngle = 0;
        }

        _loading = false;
        UpdateSummary();
        RenderPoints();
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "选择标定矩阵保存路径",
            Filter = "标定矩阵 (*.json)|*.json|所有文件 (*.*)|*.*",
            FileName = "calibration.json"
        };

        if (dialog.ShowDialog(this) == true)
        {
            MatrixPathBox.Text = dialog.FileName;
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        switch (_kind)
        {
            case CalibrationKind.Scale:
                WriteScale();
                break;
            case CalibrationKind.HandEye:
                WriteHandEye();
                break;
            case CalibrationKind.Calibration:
                WriteCalibration();
                break;
            default:
                WriteMultiPoint();
                break;
        }

        _node.NotifyChanged();
        DialogResult = true;
        Close();
    }

    private void WriteMultiPoint()
    {
        var mode = (ModeBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "九点";
        var source = (SourceBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "自动";

        Write(MultiPointCalibrationNode.ModeKey, mode);
        Write(MultiPointCalibrationNode.AutoCaptureKey, AutoCaptureBox.IsChecked == true ? "true" : "false");
        Write(MultiPointCalibrationNode.AutoSourceKey, source);
        Write(MultiPointCalibrationNode.UnitKey, string.IsNullOrWhiteSpace(UnitBox.Text) ? "mm" : UnitBox.Text.Trim());
        Write(MultiPointCalibrationNode.MaxRmseKey,
            TryParse(MaxRmseBox.Text, out var maxRmse)
                ? maxRmse.ToString("0.###", CultureInfo.InvariantCulture)
                : "0.5");
        Write(MultiPointCalibrationNode.SaveMatrixKey, SaveMatrixBox.IsChecked == true ? "true" : "false");
        Write(MultiPointCalibrationNode.MatrixPathKey, MatrixPathBox.Text.Trim());

        var targets = new List<string>();
        var samples = new List<string>();
        var pairs = new List<string>();

        foreach (var row in _rows)
        {
            targets.Add(row.StationAngle != 0
                ? string.Create(CultureInfo.InvariantCulture, $"{row.StationX:0.###},{row.StationY:0.###},{row.StationAngle:0.###}")
                : string.Create(CultureInfo.InvariantCulture, $"{row.StationX:0.###},{row.StationY:0.###}"));

            if (!row.Captured)
            {
                continue;
            }

            samples.Add(row.ImageAngle != 0
                ? string.Create(CultureInfo.InvariantCulture, $"{row.ImageX:0.###},{row.ImageY:0.###},{row.ImageAngle:0.###}")
                : string.Create(CultureInfo.InvariantCulture, $"{row.ImageX:0.###},{row.ImageY:0.###}"));

            var angle = row.ImageAngle != 0 ? row.ImageAngle : row.StationAngle;
            pairs.Add(angle != 0
                ? string.Create(CultureInfo.InvariantCulture, $"{row.ImageX:0.###},{row.ImageY:0.###},{row.StationX:0.###},{row.StationY:0.###},{angle:0.###}")
                : string.Create(CultureInfo.InvariantCulture, $"{row.ImageX:0.###},{row.ImageY:0.###},{row.StationX:0.###},{row.StationY:0.###}"));
        }

        Write(MultiPointCalibrationNode.TargetsKey, string.Join(Environment.NewLine, targets));
        Write(MultiPointCalibrationNode.SamplesKey, string.Join(Environment.NewLine, samples));
        Write(MultiPointCalibrationNode.PairsKey, string.Join(Environment.NewLine, pairs));
    }

    private void WriteScale()
    {
        var pixelLength = TryParse(ScalePixelBox.Text, out var pixel) && pixel > 0 ? pixel : 100;
        var realLength = TryParse(ScaleRealBox.Text, out var real) && real > 0 ? real : 10;

        Write("PixelLength", FormatNumber(pixelLength));
        Write("RealLength", FormatNumber(realLength));
        Write("Unit", string.IsNullOrWhiteSpace(ScaleUnitBox.Text) ? "mm" : ScaleUnitBox.Text.Trim());
        Write("InputValue", FormatNumber(TryParse(ScaleInputBox.Text, out var input) ? input : 0));
        Write("MinValue", FormatNumber(TryParse(ScaleMinBox.Text, out var min) ? min : -1_000_000));
        Write("MaxValue", FormatNumber(TryParse(ScaleMaxBox.Text, out var max) ? max : 1_000_000));
    }

    private void WriteHandEye()
    {
        var points = _rows
            .Where(r => r.Captured)
            .Select(r => string.Create(CultureInfo.InvariantCulture,
                $"{r.ImageX:0.###},{r.ImageY:0.###},{r.StationX:0.###},{r.StationY:0.###}"))
            .ToList();

        Write("Points", string.Join(Environment.NewLine, points));
        Write("TestX", FormatNumber(TryParse(HandEyeTestXBox.Text, out var testX) ? testX : 0));
        Write("TestY", FormatNumber(TryParse(HandEyeTestYBox.Text, out var testY) ? testY : 0));
        Write("AngleOffset", FormatNumber(TryParse(HandEyeAngleBox.Text, out var offset) ? offset : 0));
        Write("MaxRMSE", FormatNumber(TryParse(HandEyeMaxRmseBox.Text, out var maxRmse) ? maxRmse : 5));
    }

    private void WriteCalibration()
    {
        var pairs = _rows
            .Where(r => r.Captured)
            .Select(r => string.Create(CultureInfo.InvariantCulture,
                $"{r.ImageX:0.###},{r.ImageY:0.###},{r.StationX:0.###},{r.StationY:0.###}"))
            .ToList();

        Write("Pairs", string.Join(Environment.NewLine, pairs));
        Write("Mode", SelectedContent(CalibrationModeBox) ?? "相似变换");
        Write("ApplyToDownstream", ApplyToDownstreamBox.IsChecked == true ? "true" : "false");
        Write("MaxRmse", FormatNumber(TryParse(CalibrationMaxRmseBox.Text, out var maxRmse) ? maxRmse : 2));
        Write("Unit", string.IsNullOrWhiteSpace(CalibrationUnitBox.Text) ? "px" : CalibrationUnitBox.Text.Trim());
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void UpdateSummary()
    {
        var captured = _rows.Count(r => r.Captured);

        switch (_kind)
        {
            case CalibrationKind.Scale:
                CountText.Text = "换算预览";
                SizeText.Text = _hasImage ? $"{_imageWidth} × {_imageHeight} px" : "无图像";
                StatusText.Text = "修改参数后即时预览换算结果，点击“确定”写入节点。";
                UpdateScalePreview();
                return;

            case CalibrationKind.HandEye:
                CountText.Text = $"有效点 {captured}/{_rows.Count}";
                SizeText.Text = _hasImage
                    ? $"{_imageWidth} × {_imageHeight} px · 有效点 {captured}/{_rows.Count}"
                    : $"无图像 · 有效点 {captured}/{_rows.Count}";
                StatusText.Text = BuildHandEyeStatus();
                return;

            case CalibrationKind.Calibration:
                CountText.Text = $"有效点 {captured}/{_rows.Count}";
                SizeText.Text = _hasImage
                    ? $"{_imageWidth} × {_imageHeight} px · 有效点 {captured}/{_rows.Count}"
                    : $"无图像 · 有效点 {captured}/{_rows.Count}";
                StatusText.Text = BuildCalibrationStatus();
                return;

            default:
                CountText.Text = $"已采集 {captured}/{_expected}";
                StatusText.Text = _auto
                    ? $"自动采集：每运行一次节点记录一组图像点，当前 {captured}/{_expected}。"
                    : $"手工模式：勾选“采集”并填写图像坐标，当前 {captured}/{_expected}。";
                SizeText.Text = _hasImage
                    ? $"{_imageWidth} × {_imageHeight} px · 已采集 {captured}/{_expected}"
                    : $"无图像 · 已采集 {captured}/{_expected}";
                return;
        }
    }

    private void OnScaleFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _loading)
        {
            return;
        }

        UpdateScalePreview();
    }

    private void OnHandEyeFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _loading)
        {
            return;
        }

        UpdateSummary();
    }

    private void OnCalibrationModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loading)
        {
            return;
        }

        UpdateSummary();
    }

    private void UpdateScalePreview()
    {
        if (_kind != CalibrationKind.Scale)
        {
            return;
        }

        if (!TryParse(ScalePixelBox.Text, out var pixelLength) || pixelLength <= 0)
        {
            ScalePreviewText.Text = "已知像素长度必须大于 0。";
            return;
        }

        if (!TryParse(ScaleRealBox.Text, out var realLength) || realLength <= 0)
        {
            ScalePreviewText.Text = "实际长度必须大于 0。";
            return;
        }

        var unit = string.IsNullOrWhiteSpace(ScaleUnitBox.Text) ? "mm" : ScaleUnitBox.Text.Trim();
        var scale = realLength / pixelLength;
        var pixelValue = TryParse(ScaleInputBox.Text, out var input) ? input : 0;
        var converted = pixelValue * scale;

        var hasMin = TryParse(ScaleMinBox.Text, out var min);
        var hasMax = TryParse(ScaleMaxBox.Text, out var max);
        if (hasMin && hasMax && max < min)
        {
            (min, max) = (max, min);
        }

        var passed = (!hasMin || converted >= min) && (!hasMax || converted <= max);
        var bounds = hasMin && hasMax
            ? $"{min:0.###} ~ {max:0.###}"
            : hasMin
                ? $">= {min:0.###}"
                : hasMax
                    ? $"<= {max:0.###}"
                    : "不限";

        ScalePreviewText.Text = string.Join(Environment.NewLine,
            $"像素当量：{scale:0.######} {unit}/px",
            $"示例换算：{pixelValue:0.###} px → {converted:0.###} {unit}",
            $"上下限：{bounds} · {(passed ? "满足" : "超出")}");
    }

    private string BuildHandEyeStatus()
    {
        var pairs = _rows
            .Where(r => r.Captured)
            .Select(r => (X: r.ImageX, Y: r.ImageY, Rx: r.StationX, Ry: r.StationY))
            .ToList();

        if (pairs.Count < 2)
        {
            return "手眼标定至少需要 2 组有效对应点（勾选“采集”的行参与拟合）。";
        }

        var fit = FitSimilarity(pairs);
        if (fit is null)
        {
            return "对应点退化（重合或共线），无法拟合手眼变换。";
        }

        var value = fit.Value;
        var testX = TryParse(HandEyeTestXBox.Text, out var parsedX) ? parsedX : 0;
        var testY = TryParse(HandEyeTestYBox.Text, out var parsedY) ? parsedY : 0;
        var offset = TryParse(HandEyeAngleBox.Text, out var parsedOffset) ? parsedOffset : 0;
        var maxRmse = TryParse(HandEyeMaxRmseBox.Text, out var parsedMax) ? parsedMax : 5;

        var (robotX, robotY) = value.Apply(testX, testY);
        var angle = value.AngleDegrees + offset;
        var passed = value.Rmse <= maxRmse;

        return string.Join(Environment.NewLine,
            $"拟合：{pairs.Count} 组，尺度 {value.Scale:0.####}，角度 {value.AngleDegrees:0.###}°，RMSE {value.Rmse:0.###}（上限 {maxRmse:0.###}）· {(passed ? "满足" : "超出")}",
            $"测试点 ({testX:0.###}, {testY:0.###}) → 机器人 ({robotX:0.###}, {robotY:0.###})，角度 {angle:0.###}°");
    }

    private string BuildCalibrationStatus()
    {
        var pairs = _rows
            .Where(r => r.Captured)
            .Select(r => new CalibrationPair(r.ImageX, r.ImageY, r.StationX, r.StationY))
            .ToList();

        if (pairs.Count < 2)
        {
            return "至少需要 2 组有效对应点才能解算（勾选“采集”的行参与解算）。";
        }

        var mode = SelectedContent(CalibrationModeBox) ?? "相似变换";
        var maxRmse = TryParse(CalibrationMaxRmseBox.Text, out var parsedMax) ? parsedMax : 2;
        var unit = string.IsNullOrWhiteSpace(CalibrationUnitBox.Text) ? "px" : CalibrationUnitBox.Text.Trim();

        if (mode == "平移")
        {
            var dx = pairs.Average(p => p.StationX - p.ImageX);
            var dy = pairs.Average(p => p.StationY - p.ImageY);
            var squared = pairs.Sum(p =>
            {
                var ex = p.StationX - p.ImageX - dx;
                var ey = p.StationY - p.ImageY - dy;
                return ex * ex + ey * ey;
            });
            var rmse = Math.Sqrt(squared / pairs.Count);
            return $"平移解算：dX={dx:0.###}，dY={dy:0.###} {unit}，RMSE={rmse:0.###}（上限 {maxRmse:0.###}，{pairs.Count} 组）· {(rmse <= maxRmse ? "满足" : "超出")}";
        }

        if (mode == "仿射")
        {
            var matrix = CalibrationMatrix.SolveAffine(pairs);
            if (matrix is null)
            {
                return "对应点退化，无法解算仿射矩阵（需要 3 组以上且不共线）。";
            }

            var affineRmse = matrix.ComputeRmse(pairs);
            return $"仿射解算：角度 {matrix.AngleDegrees:0.###}°，尺度 {matrix.Scale:0.####}，RMSE {affineRmse:0.###}（上限 {maxRmse:0.###}，{pairs.Count} 组）· {(affineRmse <= maxRmse ? "满足" : "超出")}";
        }

        var fit = FitSimilarity(pairs.Select(p => (X: p.ImageX, Y: p.ImageY, Rx: p.StationX, Ry: p.StationY)).ToList());
        if (fit is null)
        {
            return "对应点退化（重合或共线），无法解算相似变换。";
        }

        var value = fit.Value;
        return $"相似解算：dX={value.Tx:0.###}，dY={value.Ty:0.###} {unit}，角度 {value.AngleDegrees:0.###}°，尺度 {value.Scale:0.####}，RMSE {value.Rmse:0.###}（上限 {maxRmse:0.###}，{pairs.Count} 组）· {(value.Rmse <= maxRmse ? "满足" : "超出")}";
    }

    private readonly record struct SimilarityFit(double Scale, double AngleDegrees, double Tx, double Ty, double Rmse)
    {
        public (double X, double Y) Apply(double x, double y)
        {
            var radians = AngleDegrees * Math.PI / 180d;
            var cos = Math.Cos(radians) * Scale;
            var sin = Math.Sin(radians) * Scale;
            return (cos * x - sin * y + Tx, sin * x + cos * y + Ty);
        }
    }

    /// <summary>二维相似变换最小二乘拟合，与手眼标定节点保持同一算法。</summary>
    private static SimilarityFit? FitSimilarity(IReadOnlyList<(double X, double Y, double Rx, double Ry)> pairs)
    {
        var count = pairs.Count;
        if (count < 2)
        {
            return null;
        }

        var mx = pairs.Average(p => p.X);
        var my = pairs.Average(p => p.Y);
        var mrx = pairs.Average(p => p.Rx);
        var mry = pairs.Average(p => p.Ry);

        var a = 0d;
        var b = 0d;
        var norm = 0d;
        foreach (var pair in pairs)
        {
            var px = pair.X - mx;
            var py = pair.Y - my;
            var qx = pair.Rx - mrx;
            var qy = pair.Ry - mry;

            a += px * qx + py * qy;
            b += px * qy - py * qx;
            norm += px * px + py * py;
        }

        if (norm < 1e-9)
        {
            return null;
        }

        var angle = Math.Atan2(b, a);
        var scale = Math.Sqrt(a * a + b * b) / norm;
        if (scale < 1e-9)
        {
            return null;
        }

        var cos = Math.Cos(angle) * scale;
        var sin = Math.Sin(angle) * scale;
        var tx = mrx - (cos * mx - sin * my);
        var ty = mry - (sin * mx + cos * my);

        var squared = 0d;
        foreach (var pair in pairs)
        {
            var rx = cos * pair.X - sin * pair.Y + tx;
            var ry = sin * pair.X + cos * pair.Y + ty;
            squared += (rx - pair.Rx) * (rx - pair.Rx) + (ry - pair.Ry) * (ry - pair.Ry);
        }

        var rmse = Math.Sqrt(squared / count);
        return new SimilarityFit(scale, angle * 180d / Math.PI, tx, ty, rmse);
    }

    private static string? SelectedContent(ComboBox box)
        => (box.SelectedItem as ComboBoxItem)?.Content?.ToString();

    private static string FormatNumber(double value)
        => value.ToString("0.######", CultureInfo.InvariantCulture);

    private void RenderPoints()
    {
        Overlay.Children.Clear();
        if (!_hasImage)
        {
            return;
        }

        var stroke = TryFindResource("AccentBrush") as Brush ?? Brushes.DeepSkyBlue;
        var foreground = TryFindResource("BrandIconForegroundBrush") as Brush ?? Brushes.White;

        foreach (var row in _rows.Where(r => r.Captured))
        {
            if (row.ImageX < 0 || row.ImageY < 0 || row.ImageX >= _imageWidth || row.ImageY >= _imageHeight)
            {
                continue;
            }

            var dot = new Ellipse
            {
                Width = 12,
                Height = 12,
                Stroke = stroke,
                StrokeThickness = 2,
                Fill = Brushes.Transparent
            };
            Canvas.SetLeft(dot, row.ImageX - 6);
            Canvas.SetTop(dot, row.ImageY - 6);
            Overlay.Children.Add(dot);

            var label = new TextBlock
            {
                Text = row.Index.ToString(CultureInfo.InvariantCulture),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = foreground,
                Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0))
            };
            Canvas.SetLeft(label, row.ImageX + 7);
            Canvas.SetTop(label, row.ImageY - 18);
            Overlay.Children.Add(label);
        }
    }

    private string GetText(string key, string defaultValue)
        => _node.Model.GetParameter(key, defaultValue);

    private void Write(string key, string value)
        => _node.Model.Parameters[key] = value;

    private static void SelectComboItem(ComboBox box, string value)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Content?.ToString(), value, StringComparison.Ordinal))
            {
                box.SelectedItem = item;
                return;
            }
        }

        if (box.Items.Count > 0)
        {
            box.SelectedIndex = 0;
        }
    }

    private static bool IsTrue(string? text)
        => string.Equals(text?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static bool TryParse(string? text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private sealed class CalibrationRow : INotifyPropertyChanged
    {
        private int _index;
        private bool _captured;
        private double _stationX;
        private double _stationY;
        private double _stationAngle;
        private double _imageX;
        private double _imageY;
        private double _imageAngle;

        public int Index
        {
            get => _index;
            set
            {
                if (_index == value) return;
                _index = value;
                OnPropertyChanged(nameof(Index));
            }
        }

        public bool Captured
        {
            get => _captured;
            set
            {
                if (_captured == value) return;
                _captured = value;
                OnPropertyChanged(nameof(Captured));
            }
        }

        public double StationX
        {
            get => _stationX;
            set
            {
                if (Math.Abs(_stationX - value) < 1e-9) return;
                _stationX = value;
                OnPropertyChanged(nameof(StationX));
            }
        }

        public double StationY
        {
            get => _stationY;
            set
            {
                if (Math.Abs(_stationY - value) < 1e-9) return;
                _stationY = value;
                OnPropertyChanged(nameof(StationY));
            }
        }

        public double StationAngle
        {
            get => _stationAngle;
            set
            {
                if (Math.Abs(_stationAngle - value) < 1e-9) return;
                _stationAngle = value;
                OnPropertyChanged(nameof(StationAngle));
            }
        }

        public double ImageX
        {
            get => _imageX;
            set
            {
                if (Math.Abs(_imageX - value) < 1e-9) return;
                _imageX = value;
                OnPropertyChanged(nameof(ImageX));
            }
        }

        public double ImageY
        {
            get => _imageY;
            set
            {
                if (Math.Abs(_imageY - value) < 1e-9) return;
                _imageY = value;
                OnPropertyChanged(nameof(ImageY));
            }
        }

        public double ImageAngle
        {
            get => _imageAngle;
            set
            {
                if (Math.Abs(_imageAngle - value) < 1e-9) return;
                _imageAngle = value;
                OnPropertyChanged(nameof(ImageAngle));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string name)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}