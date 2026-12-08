using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace VisionFlow.UI.Hmi;

/// <summary>表格控件的一行。</summary>
public sealed record HmiTableRow(string Key, string Value);

/// <summary>
/// 一个已构建的界面控件：持有真实 WPF 元素，负责外观刷新与运行时赋值。
/// 设计与运行共用同一套外观，区别只在是否响应输入。
/// </summary>
public sealed class HmiControlView
{
    internal bool Suppress;

    private Border? _flashLayer;
    private string? _lastSignature;
    private bool _hasValue;

    internal HmiControlView(HmiControlModel model, FrameworkElement element, bool designMode)
    {
        Model = model;
        Element = element;
        DesignMode = designMode;

        if (designMode)
        {
            element.IsHitTestVisible = false;
        }
    }

    public HmiControlModel Model { get; }

    public FrameworkElement Element { get; private set; }

    public bool DesignMode { get; }

    /// <summary>绑定值变化时是否闪烁高亮（运行模式有效）。</summary>
    public bool FlashEnabled { get; set; } = true;

    public event EventHandler<string>? InputCommitted;

    public event EventHandler? CommandInvoked;

    internal Border? Frame { get; set; }

    internal TextBlock? Caption { get; set; }

    internal TextBox? Input { get; set; }

    internal Button? Trigger { get; set; }

    internal Slider? SliderControl { get; set; }

    internal TextBlock? SliderValue { get; set; }

    internal ProgressBar? Progress { get; set; }

    internal TextBlock? ProgressValue { get; set; }

    internal Ellipse? Light { get; set; }

    internal TextBlock? LightLabel { get; set; }

    internal Image? ImageView { get; set; }

    internal TextBlock? ImageHint { get; set; }

    internal DataGrid? GridView { get; set; }

    internal ObservableCollection<HmiTableRow>? Rows { get; set; }

    /// <summary>按模型属性刷新外观（设计器改属性、运行时属性热更新都会调用）。</summary>
    public void RefreshAppearance()
    {
        var model = Model;
        var foreground = HmiVisuals.From(model.Foreground) ?? HmiVisuals.Resource("TextPrimaryBrush", Color.FromRgb(0xF3, 0xF7, 0xFA));
        var background = HmiVisuals.From(model.Background);

        switch (model.Kind)
        {
            case HmiControlKind.Text:
                if (Caption is not null)
                {
                    Caption.Text = model.Text;
                    Caption.FontSize = model.FontSize;
                    Caption.Foreground = foreground;
                    Caption.TextWrapping = TextWrapping.Wrap;
                }

                if (Frame is not null)
                {
                    Frame.Background = background ?? Brushes.Transparent;
                }

                break;

            case HmiControlKind.NumberInput:
                if (Input is not null)
                {
                    Input.FontSize = model.FontSize;
                    Input.Foreground = foreground;
                    Input.IsReadOnly = model.ReadOnly;
                    if (!Input.IsKeyboardFocusWithin)
                    {
                        Input.Text = model.Text;
                    }
                }

                if (Frame is not null)
                {
                    Frame.Background = background ?? Brushes.Transparent;
                }

                break;

            case HmiControlKind.Button:
                if (Trigger is not null)
                {
                    Trigger.Content = model.Text;
                    Trigger.FontSize = model.FontSize;
                    Trigger.Background = background
                                        ?? HmiVisuals.Resource("AccentDimBrush", Color.FromRgb(0x2F, 0x9A, 0xA8));
                    Trigger.Foreground = HmiVisuals.From(model.Foreground)
                                         ?? HmiVisuals.Resource("BrandIconForegroundBrush", Color.FromRgb(0x04, 0x23, 0x2A));
                }

                break;

            case HmiControlKind.Slider:
                if (SliderControl is not null)
                {
                    SliderControl.Minimum = model.MinValue;
                    SliderControl.Maximum = model.MaxValue > model.MinValue ? model.MaxValue : model.MinValue + 1;
                    SliderControl.SmallChange = model.Step;
                    SliderControl.LargeChange = Math.Max(model.Step, (SliderControl.Maximum - SliderControl.Minimum) / 10);
                    SliderControl.TickFrequency = model.Step;
                    SliderControl.IsSnapToTickEnabled = model.Step > 0;
                }

                UpdateSliderLabel();
                if (SliderValue is not null)
                {
                    SliderValue.Foreground = HmiVisuals.From(model.Foreground)
                                             ?? HmiVisuals.Resource("TextSecondaryBrush", Color.FromRgb(0xC3, 0xD0, 0xD9));
                    SliderValue.FontSize = Math.Max(10, model.FontSize);
                }

                break;

            case HmiControlKind.ProgressBar:
                if (Progress is not null)
                {
                    Progress.Minimum = model.MinValue;
                    Progress.Maximum = model.MaxValue > model.MinValue ? model.MaxValue : model.MinValue + 1;
                    Progress.Height = Math.Max(10, model.Height);
                }

                break;

            case HmiControlKind.StatusLight:
                if (LightLabel is not null)
                {
                    LightLabel.Text = model.Text;
                    LightLabel.FontSize = model.FontSize;
                    LightLabel.Foreground = foreground;
                }

                if (Frame is not null)
                {
                    Frame.Background = background ?? Brushes.Transparent;
                }

                break;

            case HmiControlKind.Image:
                if (ImageHint is not null)
                {
                    ImageHint.Text = string.IsNullOrWhiteSpace(model.Text) ? "图像" : model.Text;
                    ImageHint.FontSize = Math.Max(10, model.FontSize);
                    ImageHint.Foreground = foreground;
                }

                if (Frame is not null)
                {
                    Frame.Background = background
                                       ?? HmiVisuals.Resource("ImageBackdropBrush", Color.FromRgb(0x15, 0x1C, 0x21));
                }

                break;

            case HmiControlKind.Table:
                if (Frame is not null)
                {
                    Frame.Background = background
                                       ?? HmiVisuals.Resource("CardBrush", Color.FromRgb(0x30, 0x3B, 0x45));
                }

                break;
        }
    }

    /// <summary>运行时把绑定求值结果写入控件；值发生变化时高亮闪烁一次。</summary>
    public void Apply(HmiRuntimeValue value)
    {
        var changed = DetectChange(value);

        switch (Model.Kind)
        {
            case HmiControlKind.Text:
                if (Caption is not null)
                {
                    Caption.Text = string.IsNullOrEmpty(value.Text) ? Model.Text : value.Text;
                }

                break;

            case HmiControlKind.NumberInput:
                if (Input is not null && !Input.IsKeyboardFocusWithin)
                {
                    Input.Text = string.IsNullOrEmpty(value.Text) ? Model.Text : value.Text;
                }

                break;

            case HmiControlKind.Slider:
                if (SliderControl is not null)
                {
                    Suppress = true;
                    SliderControl.Value = Clamp(value.Number, SliderControl.Minimum, SliderControl.Maximum);
                    Suppress = false;
                    UpdateSliderLabel();
                }

                break;

            case HmiControlKind.ProgressBar:
                if (Progress is not null)
                {
                    var number = Clamp(value.Number, Progress.Minimum, Progress.Maximum);
                    Progress.Value = number;
                    if (ProgressValue is not null)
                    {
                        ProgressValue.Text = string.IsNullOrEmpty(value.Text)
                            ? $"{number:0.#}"
                            : value.Text;
                    }
                }

                break;

            case HmiControlKind.StatusLight:
                if (Light is not null)
                {
                    Light.Fill = value.Flag
                        ? HmiVisuals.Resource("SuccessBrush", Color.FromRgb(0x66, 0xBB, 0x6A))
                        : HmiVisuals.Resource("DangerBrush", Color.FromRgb(0xEF, 0x53, 0x50));
                }

                if (LightLabel is not null)
                {
                    LightLabel.Text = string.IsNullOrEmpty(value.Text) ? Model.Text : value.Text;
                }

                break;

            case HmiControlKind.Image:
                if (ImageView is not null)
                {
                    ImageView.Source = value.Image;
                }

                if (ImageHint is not null)
                {
                    ImageHint.Visibility = value.Image is null ? Visibility.Visible : Visibility.Collapsed;
                    if (value.Image is null && !string.IsNullOrWhiteSpace(value.Text))
                    {
                        ImageHint.Text = value.Text;
                    }
                }

                break;

            case HmiControlKind.Table:
                if (Rows is not null && value.Rows is not null)
                {
                    Rows.Clear();
                    foreach (var row in value.Rows)
                    {
                        Rows.Add(new HmiTableRow(row.Key, row.Value));
                    }
                }

                break;
        }

        if (changed)
        {
            Flash();
        }
    }

    /// <summary>把运行值包装成可比较的快照，用来判断本次推送是否真的带来了变化。</summary>
    private bool DetectChange(HmiRuntimeValue value)
    {
        var signature = BuildSignature(value);
        var changed = _hasValue && !string.Equals(signature, _lastSignature, StringComparison.Ordinal);
        _lastSignature = signature;
        _hasValue = true;
        return changed;
    }

    private static string BuildSignature(HmiRuntimeValue value)
    {
        var builder = new StringBuilder(96);
        builder.Append(value.Text ?? string.Empty)
            .Append('|')
            .Append(value.Number.ToString("R", CultureInfo.InvariantCulture))
            .Append('|')
            .Append(value.Flag ? '1' : '0');

        if (value.Image is not null)
        {
            builder.Append("|img:")
                .Append(RuntimeHelpers.GetHashCode(value.Image))
                .Append(':')
                .Append(value.Image.PixelWidth)
                .Append('x')
                .Append(value.Image.PixelHeight);
        }

        if (value.Rows is not null)
        {
            foreach (var row in value.Rows)
            {
                builder.Append("|row:").Append(row.Key).Append('=').Append(row.Value);
            }
        }

        return builder.ToString();
    }

    /// <summary>两次短促的高亮脉冲，提示该控件的绑定值刚刚变化。</summary>
    private void Flash()
    {
        if (!FlashEnabled || _flashLayer is null)
        {
            return;
        }

        var animation = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(680)
        };
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0.2, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(300))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0.9, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(410))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(680))));

        _flashLayer.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    internal void AttachFlashLayer(FrameworkElement host, Border layer)
    {
        Element = host;
        _flashLayer = layer;
    }

    internal void UpdateSliderLabel()
    {
        if (SliderValue is null || SliderControl is null)
        {
            return;
        }

        var digits = Math.Clamp(Model.Digits, 0, 6);
        var text = SliderControl.Value.ToString("F" + digits, CultureInfo.InvariantCulture);
        SliderValue.Text = string.IsNullOrWhiteSpace(Model.Unit) ? text : $"{text} {Model.Unit}";
    }

    internal void RaiseCommand()
    {
        CommandInvoked?.Invoke(this, EventArgs.Empty);
    }

    internal void CommitInput()
    {
        if (Input is not null && !Model.ReadOnly)
        {
            InputCommitted?.Invoke(this, Input.Text);
        }
    }

    internal void CommitSlider()
    {
        if (SliderControl is not null)
        {
            InputCommitted?.Invoke(this, SliderControl.Value.ToString("0.######", CultureInfo.InvariantCulture));
        }
    }

    private static double Clamp(double value, double min, double max)
    {
        if (double.IsNaN(value)) return min;
        if (value < min) return min;
        return value > max ? max : value;
    }
}

/// <summary>动态控件工厂：按模型创建真实 WPF 控件。</summary>
public static class HmiControlFactory
{
    public static HmiControlView Create(HmiControlModel model, bool designMode)
    {
        ArgumentNullException.ThrowIfNull(model);

        HmiControlView view = model.Kind switch
        {
            HmiControlKind.Text => CreateText(model, designMode),
            HmiControlKind.NumberInput => CreateNumberInput(model, designMode),
            HmiControlKind.Button => CreateButton(model, designMode),
            HmiControlKind.Slider => CreateSlider(model, designMode),
            HmiControlKind.ProgressBar => CreateProgress(model, designMode),
            HmiControlKind.StatusLight => CreateStatusLight(model, designMode),
            HmiControlKind.Image => CreateImage(model, designMode),
            _ => CreateTable(model, designMode)
        };

        view.RefreshAppearance();

        if (!designMode)
        {
            // 运行模式给每个控件套一层高亮边框，绑定值变化时短暂闪烁。
            var host = new Grid();
            var flash = new Border
            {
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(6),
                BorderBrush = HmiVisuals.Resource("AccentBrush", Color.FromRgb(0x5B, 0xD8, 0xE8)),
                IsHitTestVisible = false,
                SnapsToDevicePixels = true,
                Opacity = 0
            };

            host.Children.Add(view.Element);
            host.Children.Add(flash);
            view.AttachFlashLayer(host, flash);
        }

        return view;
    }

    private static HmiControlView CreateText(HmiControlModel model, bool designMode)
    {
        var text = new TextBlock
        {
            Text = model.Text,
            FontSize = model.FontSize,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };

        var frame = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            Child = text
        };

        return new HmiControlView(model, frame, designMode) { Frame = frame, Caption = text };
    }

    private static HmiControlView CreateNumberInput(HmiControlModel model, bool designMode)
    {
        var box = new TextBox
        {
            Text = model.Text,
            FontSize = model.FontSize,
            Height = double.NaN,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsReadOnly = model.ReadOnly
        };

        if (Application.Current?.TryFindResource("DarkTextBox") is Style style)
        {
            box.Style = style;
        }

        var view = new HmiControlView(model, box, designMode) { Input = box };

        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                view.CommitInput();
                e.Handled = true;
            }
        };
        box.LostFocus += (_, _) => view.CommitInput();

        return view;
    }

    private static HmiControlView CreateButton(HmiControlModel model, bool designMode)
    {
        var button = new Button
        {
            Content = model.Text,
            FontSize = model.FontSize,
            Padding = new Thickness(12, 4, 12, 4),
            Cursor = designMode ? Cursors.Arrow : Cursors.Hand
        };

        if (Application.Current?.TryFindResource("MaterialDesignRaisedButton") is Style style)
        {
            button.Style = style;
        }

        var view = new HmiControlView(model, button, designMode) { Trigger = button };

        button.Click += (_, _) =>
        {
            if (!designMode)
            {
                view.RaiseCommand();
            }
        };

        return view;
    }

    private static HmiControlView CreateSlider(HmiControlModel model, bool designMode)
    {
        var slider = new Slider
        {
            Minimum = model.MinValue,
            Maximum = model.MaxValue > model.MinValue ? model.MaxValue : model.MinValue + 1,
            Value = model.MinValue,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };

        var valueText = new TextBlock
        {
            FontSize = Math.Max(10, model.FontSize),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            MinWidth = 46,
            TextAlignment = TextAlignment.Right
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(slider, 0);
        Grid.SetColumn(valueText, 1);
        grid.Children.Add(slider);
        grid.Children.Add(valueText);

        var frame = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(4, 0, 4, 0),
            Child = grid
        };

        var view = new HmiControlView(model, frame, designMode)
        {
            Frame = frame,
            SliderControl = slider,
            SliderValue = valueText
        };

        slider.ValueChanged += (_, _) =>
        {
            if (!view.Suppress)
            {
                view.UpdateSliderLabel();
            }
        };

        if (!designMode)
        {
            slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => view.CommitSlider()));
            slider.PreviewMouseLeftButtonUp += (_, _) => view.CommitSlider();
            slider.KeyUp += (_, _) => view.CommitSlider();
        }

        return view;
    }

    private static HmiControlView CreateProgress(HmiControlModel model, bool designMode)
    {
        var bar = new ProgressBar
        {
            Minimum = model.MinValue,
            Maximum = model.MaxValue > model.MinValue ? model.MaxValue : model.MinValue + 1,
            Height = Math.Max(10, model.Height),
            VerticalAlignment = VerticalAlignment.Center
        };

        var label = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = Math.Max(10, model.FontSize),
            Foreground = HmiVisuals.Resource("TextSecondaryBrush", Color.FromRgb(0xC3, 0xD0, 0xD9)),
            IsHitTestVisible = false
        };

        var grid = new Grid();
        grid.Children.Add(bar);
        grid.Children.Add(label);

        return new HmiControlView(model, grid, designMode)
        {
            Progress = bar,
            ProgressValue = label
        };
    }

    private static HmiControlView CreateStatusLight(HmiControlModel model, bool designMode)
    {
        var light = new Ellipse
        {
            Width = 30,
            Height = 30,
            Fill = HmiVisuals.Resource("TextMutedBrush", Color.FromRgb(0x9B, 0xAB, 0xB6)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4)
        };

        var label = new TextBlock
        {
            Text = model.Text,
            FontSize = model.FontSize,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var panel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        panel.Children.Add(light);
        panel.Children.Add(label);

        var frame = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(6),
            Child = panel
        };

        return new HmiControlView(model, frame, designMode)
        {
            Frame = frame,
            Light = light,
            LightLabel = label
        };
    }

    private static HmiControlView CreateImage(HmiControlModel model, bool designMode)
    {
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true
        };

        var hint = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(model.Text) ? "图像" : model.Text,
            FontSize = Math.Max(10, model.FontSize),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };

        var grid = new Grid();
        grid.Children.Add(image);
        grid.Children.Add(hint);

        var frame = new Border
        {
            Background = HmiVisuals.Resource("ImageBackdropBrush", Color.FromRgb(0x15, 0x1C, 0x21)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(2),
            Child = grid
        };

        return new HmiControlView(model, frame, designMode)
        {
            Frame = frame,
            ImageView = image,
            ImageHint = hint
        };
    }

    private static HmiControlView CreateTable(HmiControlModel model, bool designMode)
    {
        var rows = new ObservableCollection<HmiTableRow>();
        if (designMode)
        {
            rows.Add(new HmiTableRow("Key", "运行后显示输出键值"));
        }

        var grid = new DataGrid
        {
            ItemsSource = rows,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            CanUserResizeRows = false,
            IsReadOnly = true,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            RowHeight = 22,
            FontSize = Math.Max(10, model.FontSize - 1),
            BorderThickness = new Thickness(0)
        };

        if (Application.Current?.TryFindResource("DataGridDark") is Style style)
        {
            grid.Style = style;
        }

        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "键",
            Binding = new System.Windows.Data.Binding(nameof(HmiTableRow.Key)),
            Width = new DataGridLength(120)
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "值",
            Binding = new System.Windows.Data.Binding(nameof(HmiTableRow.Value)),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });

        var frame = new Border
        {
            Background = HmiVisuals.Resource("CardBrush", Color.FromRgb(0x30, 0x3B, 0x45)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(2),
            Child = grid
        };

        return new HmiControlView(model, frame, designMode)
        {
            Frame = frame,
            GridView = grid,
            Rows = rows
        };
    }
}

internal static class HmiVisuals
{
    public static Brush? From(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return null;
        }

        try
        {
            if (new BrushConverter().ConvertFromString(hex) is Brush brush)
            {
                if (brush.CanFreeze)
                {
                    brush.Freeze();
                }

                return brush;
            }
        }
        catch
        {
            // 颜色字符串不合法时回退到主题色。
        }

        return null;
    }

    public static Brush Resource(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush)
        {
            return brush;
        }

        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }
}