using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using VisionFlow.UI.Hmi;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

/// <summary>
/// 操作界面设计器：左侧控件工具箱、中间设计/运行画布、右侧属性与绑定配置。
/// 布局按工作流 Id 自动保存，支持模板、导入导出与设计/运行模式切换。
/// </summary>
public partial class HmiStudioWindow : Window
{
    private readonly WorkflowEditorViewModel _editor;
    private readonly WorkflowDocument _document;
    private readonly Dictionary<HmiControlModel, Grid> _designItems = new();
    private readonly Dictionary<HmiControlModel, Border> _designFrames = new();
    private readonly Dictionary<HmiControlModel, HmiControlView> _designViews = new();
    private readonly Dictionary<string, HmiControlView> _runtimeViews = new(StringComparer.Ordinal);

    private HmiDocument _layout = new();
    private HmiPage? _currentPage;
    private HmiControlModel? _selected;
    private HmiBindingEngine? _engine;
    private bool _design = true;
    private bool _suppressPageEvent;
    private bool _buildingProperty;
    private double _zoom = 1.0;
    private int _lastNodeCount;

    private bool _dragging;
    private HmiControlModel? _dragModel;
    private Grid? _dragHost;
    private Point _dragStart;
    private double _dragOriginX;
    private double _dragOriginY;

    private bool _panning;
    private Point _panStart;
    private double _panHorizontal;
    private double _panVertical;

    public HmiStudioWindow(WorkflowEditorViewModel editor)
    {
        InitializeComponent();

        _editor = editor;
        _document = editor.Document;
        _lastNodeCount = _document.Nodes.Count;

        ToolboxList.ItemsSource = HmiControlCatalog.Items;
        TemplateBox.ItemsSource = HmiTemplates.Items;
        TemplateBox.SelectedIndex = 0;

        _layout = HmiLayoutStore.LoadForWorkflow(_document.WorkflowId) ?? HmiTemplates.CreateBlank(_document);
        _layout.WorkflowId = _document.WorkflowId;
        _layout.WorkflowName = _document.WorkflowName;
        _layout.EnsurePage();
        HighlightToggle.IsChecked = _layout.HighlightChanges;

        _document.Changed += OnDocumentChanged;

        ReloadPages();
        Loaded += (_, _) =>
        {
            RefreshPage();
            SetMode(true);
        };
    }

    private void ReloadPages()
    {
        _suppressPageEvent = true;
        PageTabs.ItemsSource = null;
        PageTabs.ItemsSource = _layout.Pages;
        PageTabs.SelectedIndex = Math.Clamp(_layout.SelectedPageIndex, 0, Math.Max(0, _layout.Pages.Count - 1));
        _suppressPageEvent = false;
        WorkflowCaption.Text = $"{_document.WorkflowName} · {_document.WorkflowId[..Math.Min(8, _document.WorkflowId.Length)]}";
    }

    // ────────────────────────────── 页面与画布 ──────────────────────────────

    private void OnPageTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPageEvent || PageTabs.SelectedIndex < 0)
        {
            return;
        }

        _layout.SelectedPageIndex = PageTabs.SelectedIndex;
        _selected = null;
        RefreshPage();

        if (!_design)
        {
            BuildRuntimePage();
        }
    }

    private void RefreshPage()
    {
        _currentPage = _layout.EnsurePage();

        DesignSurface.Width = _currentPage.Width;
        DesignSurface.Height = _currentPage.Height;
        DesignSurface.Background = HmiVisuals.From(_currentPage.Background)
                                   ?? HmiVisuals.Resource("CanvasBackdropBrush", Color.FromRgb(0x19, 0x21, 0x28));

        DesignCanvas.Children.Clear();
        _designItems.Clear();
        _designFrames.Clear();
        _designViews.Clear();

        foreach (var control in _currentPage.Controls)
        {
            AddDesignItem(control);
        }

        ApplyZoom();
        UpdatePageHint();

        var keep = _selected is not null && _currentPage.Controls.Contains(_selected) ? _selected : null;
        Select(keep);

        if (!_design)
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyHint.Visibility = _currentPage.Controls.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdatePageHint()
    {
        if (_currentPage is null) return;
        var migration = _layout.MigrationNotes.Count > 0
            ? $" · 已迁移 {_layout.MigrationNotes.Count} 项"
            : string.Empty;
        PageHint.Text = $"{_currentPage.Width:0}×{_currentPage.Height:0} · {_currentPage.Controls.Count} 个控件 · 布局 {_layout.Name} (v{_layout.Version}){migration}";
    }

    private void AddDesignItem(HmiControlModel model)
    {
        var view = HmiControlFactory.Create(model, designMode: true);

        var frame = new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            CornerRadius = new CornerRadius(2),
            IsHitTestVisible = false
        };

        var thumb = new Thumb
        {
            Width = 11,
            Height = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = HmiVisuals.Resource("AccentBrush", Color.FromRgb(0x5B, 0xD8, 0xE8)),
            BorderBrush = HmiVisuals.Resource("AppBackgroundBrush", Color.FromRgb(0x1B, 0x22, 0x29)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.SizeNWSE,
            Margin = new Thickness(0, 0, -1, -1),
            Tag = model
        };

        var host = new Grid
        {
            Width = model.Width,
            Height = model.Height,
            Background = Brushes.Transparent,
            Tag = model
        };
        host.Children.Add(view.Element);
        host.Children.Add(frame);
        host.Children.Add(thumb);

        Canvas.SetLeft(host, model.X);
        Canvas.SetTop(host, model.Y);

        host.MouseLeftButtonDown += OnDesignItemMouseDown;
        host.MouseMove += OnDesignItemMouseMove;
        host.MouseLeftButtonUp += OnDesignItemMouseUp;

        thumb.DragDelta += OnResizeDragDelta;
        thumb.DragCompleted += (_, _) => BuildPropertyPanel();

        DesignCanvas.Children.Add(host);
        _designItems[model] = host;
        _designFrames[model] = frame;
        _designViews[model] = view;
    }

    private void OnDesignItemMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_design || sender is not Grid host || host.Tag is not HmiControlModel model)
        {
            return;
        }

        if (FindAncestor<Thumb>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        Select(model);

        _dragging = true;
        _dragModel = model;
        _dragHost = host;
        _dragStart = e.GetPosition(DesignCanvas);
        _dragOriginX = model.X;
        _dragOriginY = model.Y;
        host.CaptureMouse();
        e.Handled = true;
    }

    private void OnDesignItemMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || _dragModel is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var point = e.GetPosition(DesignCanvas);
        var page = _currentPage;
        if (page is null) return;

        _dragModel.X = Math.Clamp(_dragOriginX + (point.X - _dragStart.X), 0, Math.Max(0, page.Width - _dragModel.Width));
        _dragModel.Y = Math.Clamp(_dragOriginY + (point.Y - _dragStart.Y), 0, Math.Max(0, page.Height - _dragModel.Height));
        UpdateItemBounds(_dragModel);
        e.Handled = true;
    }

    private void OnDesignItemMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;

        _dragging = false;
        _dragHost?.ReleaseMouseCapture();
        _dragHost = null;
        _dragModel = null;
        e.Handled = true;
    }

    private void OnResizeDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb { Tag: HmiControlModel model })
        {
            return;
        }

        var page = _currentPage;
        if (page is null) return;

        model.Width = Math.Clamp(model.Width + e.HorizontalChange, 24, Math.Max(24, page.Width - model.X));
        model.Height = Math.Clamp(model.Height + e.VerticalChange, 18, Math.Max(18, page.Height - model.Y));
        UpdateItemBounds(model);
        UpdatePageHint();
    }

    private void UpdateItemBounds(HmiControlModel model)
    {
        if (_designItems.TryGetValue(model, out var host))
        {
            Canvas.SetLeft(host, model.X);
            Canvas.SetTop(host, model.Y);
            host.Width = model.Width;
            host.Height = model.Height;
        }

        if (_designViews.TryGetValue(model, out var view))
        {
            view.RefreshAppearance();
        }
    }

    private void Select(HmiControlModel? model)
    {
        _selected = model;

        var accent = HmiVisuals.Resource("AccentBrush", Color.FromRgb(0x5B, 0xD8, 0xE8));
        foreach (var pair in _designFrames)
        {
            var active = ReferenceEquals(pair.Key, model);
            pair.Value.BorderBrush = active ? accent : Brushes.Transparent;
            pair.Value.BorderThickness = new Thickness(active ? 2 : 1);
        }

        if (_design)
        {
            BuildPropertyPanel();
        }
    }

    private void OnDesignCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_design) return;
        if (ReferenceEquals(e.OriginalSource, DesignCanvas))
        {
            Select(null);
        }
    }

    // ────────────────────────────── 工具箱拖拽 ──────────────────────────────

    private void OnToolboxMouseMove(object sender, MouseEventArgs e)
    {
        if (!_design || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (sender is FrameworkElement { Tag: HmiControlCatalogItem item })
        {
            DragDrop.DoDragDrop((DependencyObject)sender,
                new DataObject("HmiControlKind", item.Kind.ToString()),
                DragDropEffects.Copy);
        }
    }

    private void OnCanvasDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _design && e.Data.GetDataPresent("HmiControlKind")
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnCanvasDrop(object sender, DragEventArgs e)
    {
        if (!_design || _currentPage is null)
        {
            return;
        }

        if (e.Data.GetData("HmiControlKind") is not string key
            || !Enum.TryParse<HmiControlKind>(key, out var kind))
        {
            return;
        }

        var item = HmiControlCatalog.Find(kind);
        var point = e.GetPosition(DesignCanvas);
        var model = item.Create(
            Math.Max(0, Math.Round(point.X - item.DefaultWidth / 2)),
            Math.Max(0, Math.Round(point.Y - item.DefaultHeight / 2)));

        AddControl(model);
        e.Handled = true;
    }

    private void AddControl(HmiControlModel model)
    {
        if (_currentPage is null) return;

        model.X = Math.Clamp(model.X, 0, Math.Max(0, _currentPage.Width - model.Width));
        model.Y = Math.Clamp(model.Y, 0, Math.Max(0, _currentPage.Height - model.Height));

        _currentPage.Controls.Add(model);
        AddDesignItem(model);
        Select(model);
        UpdatePageHint();
        SetStatus($"已添加控件：{HmiControlCatalog.TitleOf(model.Kind)}");
    }

    // ────────────────────────────── 缩放 ──────────────────────────────

    private void ApplyZoom()
    {
        DesignSurface.LayoutTransform = new ScaleTransform(_zoom, _zoom);
        ZoomText.Text = $"{_zoom * 100:0}%";
    }

    private void OnDecreaseZoomClick(object sender, RoutedEventArgs e) => SetZoom(_zoom - 0.1);

    private void OnIncreaseZoomClick(object sender, RoutedEventArgs e) => SetZoom(_zoom + 0.1);

    private void OnFitZoomClick(object sender, RoutedEventArgs e)
    {
        if (_currentPage is null) return;

        var availableWidth = Math.Max(200, CanvasHost.ActualWidth - 56);
        var availableHeight = Math.Max(160, CanvasHost.ActualHeight - 56);
        var zoom = Math.Min(availableWidth / _currentPage.Width, availableHeight / _currentPage.Height);
        SetZoom(zoom);
    }

    private void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, 0.25, 4);
        ApplyZoom();
    }

    private void OnCanvasHostMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_design || (Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }

        SetZoom(_zoom + (e.Delta > 0 ? 0.1 : -0.1));
        e.Handled = true;
    }

    private void OnDesignScrollPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_design || e.MiddleButton != MouseButtonState.Pressed)
        {
            return;
        }

        _panning = true;
        _panStart = e.GetPosition(DesignScroll);
        _panHorizontal = DesignScroll.HorizontalOffset;
        _panVertical = DesignScroll.VerticalOffset;
        DesignScroll.CaptureMouse();
        DesignScroll.Cursor = Cursors.Hand;
        e.Handled = true;
    }

    private void OnDesignScrollPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning)
        {
            return;
        }

        var point = e.GetPosition(DesignScroll);
        DesignScroll.ScrollToHorizontalOffset(_panHorizontal - (point.X - _panStart.X));
        DesignScroll.ScrollToVerticalOffset(_panVertical - (point.Y - _panStart.Y));
        e.Handled = true;
    }

    private void OnDesignScrollPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panning || e.MiddleButton != MouseButtonState.Released)
        {
            return;
        }

        _panning = false;
        DesignScroll.ReleaseMouseCapture();
        DesignScroll.Cursor = null;
        e.Handled = true;
    }

    // ────────────────────────────── 设计/运行模式 ──────────────────────────────

    private void OnDesignModeClick(object sender, RoutedEventArgs e) => SetMode(true);

    private void OnRuntimeModeClick(object sender, RoutedEventArgs e) => SetMode(false);

    private void SetMode(bool design)
    {
        _design = design;

        DesignScroll.Visibility = design ? Visibility.Visible : Visibility.Collapsed;
        RuntimeHost.Visibility = design ? Visibility.Collapsed : Visibility.Visible;
        RuntimeTools.Visibility = design ? Visibility.Collapsed : Visibility.Visible;
        EmptyHint.Visibility = design && _currentPage is { Controls.Count: 0 }
            ? Visibility.Visible
            : Visibility.Collapsed;

        var accent = HmiVisuals.Resource("AccentBrush", Color.FromRgb(0x5B, 0xD8, 0xE8));
        var secondary = HmiVisuals.Resource("TextSecondaryBrush", Color.FromRgb(0xC3, 0xD0, 0xD9));
        DesignModeButton.Foreground = design ? accent : secondary;
        RuntimeModeButton.Foreground = design ? secondary : accent;

        if (design)
        {
            _engine?.UnregisterAll();
            _engine?.Dispose();
            _engine = null;
            _runtimeViews.Clear();
            RuntimeCanvas.Children.Clear();
            RefreshPage();
            SetStatus("设计模式：从工具箱拖入控件，选中后可在右侧配置绑定。");
        }
        else
        {
            SaveLayout(silent: true);
            BuildRuntimePage();
            SetStatus("运行模式：点击“运行整个流程”，或使用绑定为命令的按钮。");
        }
    }

    private void EnsureEngine()
    {
        if (_engine is not null) return;

        _engine = new HmiBindingEngine(
            _document,
            _editor.EventAggregator,
            async () => { await _editor.RunAsync(); },
            async nodeId =>
            {
                var node = _document.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
                if (node is not null)
                {
                    await _editor.RunNodeAsync(node, includeUpstream: true);
                }
            },
            () => _editor.IsRunning);
    }

    private void BuildRuntimePage()
    {
        _currentPage = _layout.EnsurePage();
        RuntimeCanvas.Children.Clear();
        _runtimeViews.Clear();

        RuntimePageBorder.Width = _currentPage.Width;
        RuntimePageBorder.Height = _currentPage.Height;
        RuntimePageBorder.Background = HmiVisuals.From(_currentPage.Background)
                                        ?? HmiVisuals.Resource("PanelBrush", Color.FromRgb(0x23, 0x2C, 0x34));

        EnsureEngine();
        _engine!.UnregisterAll();

        foreach (var control in _currentPage.Controls)
        {
            var view = HmiControlFactory.Create(control, designMode: false);
            view.FlashEnabled = _layout.HighlightChanges;
            view.Element.Width = control.Width;
            view.Element.Height = control.Height;
            Canvas.SetLeft(view.Element, control.X);
            Canvas.SetTop(view.Element, control.Y);

            RuntimeCanvas.Children.Add(view.Element);
            _runtimeViews[control.Id] = view;

            view.InputCommitted += (_, text) => OnRuntimeInput(control, view, text);
            view.CommandInvoked += (_, _) => OnRuntimeCommand(control);

            if (!HmiBindingCatalog.IsIncomplete(control.Binding, control.Kind))
            {
                _engine.Register(control, value =>
                {
                    view.RefreshAppearance();
                    view.Apply(value);
                });
            }
        }

        BuildRuntimePanel();
        UpdatePageHint();
    }

    private async void OnRuntimeInput(HmiControlModel control, HmiControlView view, string text)
    {
        if (_engine is null) return;

        try
        {
            await _engine.WriteParameterAsync(control, text);
            view.Apply(_engine.Resolve(control));
            var target = string.IsNullOrWhiteSpace(control.Binding.Key)
                ? control.Binding.NodeName
                : $"{control.Binding.NodeName}.{control.Binding.Key}";
            SetStatus($"已写回参数：{target} = {text}" + (control.Binding.AutoRun ? "，已触发运行。" : "。"));
        }
        catch (Exception ex)
        {
            SetStatus($"写回参数失败：{ex.Message}");
        }
    }

    private async void OnRuntimeCommand(HmiControlModel control)
    {
        if (_engine is null) return;

        if (_editor.IsRunning)
        {
            SetStatus("当前正在运行，命令已忽略。");
            return;
        }

        try
        {
            SetStatus("收到界面命令，正在触发运行…");
            await _engine.ExecuteAsync(control.Binding);
            SetStatus(_editor.StatusMessage);
        }
        catch (Exception ex)
        {
            SetStatus($"触发运行失败：{ex.Message}");
        }
    }

    private void OnRunWorkflowClick(object sender, RoutedEventArgs e)
    {
        if (_editor.IsRunning)
        {
            SetStatus("当前正在运行。");
            return;
        }

        _ = RunWorkflowAsync();
    }

    private async Task RunWorkflowAsync()
    {
        SetStatus("正在运行整个工作流…");
        try
        {
            await _editor.RunAsync();
            _engine?.RefreshAll();
            SetStatus(_editor.StatusMessage);
        }
        catch (Exception ex)
        {
            SetStatus($"运行失败：{ex.Message}");
        }
    }

    private void OnRefreshRuntimeClick(object sender, RoutedEventArgs e)
    {
        _engine?.RefreshAll();
        SetStatus("已刷新运行值。");
    }

    private void OnHighlightToggleClick(object sender, RoutedEventArgs e)
    {
        _layout.HighlightChanges = HighlightToggle.IsChecked == true;
        ApplyHighlightSetting();
        SetStatus(_layout.HighlightChanges
            ? "已开启绑定值变化高亮：节点输出更新时控件会短暂闪烁。"
            : "已关闭绑定值变化高亮。");
    }

    private void ApplyHighlightSetting()
    {
        foreach (var view in _runtimeViews.Values)
        {
            view.FlashEnabled = _layout.HighlightChanges;
        }
    }

    private void BuildRuntimePanel()
    {
        _buildingProperty = true;
        PropertyPanel.Children.Clear();

        AddSection("运行模式");
        AddHint("界面按当前布局渲染；显示控件实时接收节点输出，输入控件写回参数，命令按钮触发运行。");
        AddActionButton("运行整个流程", (_, _) => OnRunWorkflowClick(this, new RoutedEventArgs()));
        AddActionButton("刷新当前值", (_, _) => OnRefreshRuntimeClick(this, new RoutedEventArgs()));
        AddCheckBox("绑定值变化时闪烁", _layout.HighlightChanges, value =>
        {
            _layout.HighlightChanges = value;
            HighlightToggle.IsChecked = value;
            ApplyHighlightSetting();
        });

        AddSection("绑定概览");
        var page = _layout.EnsurePage();
        if (page.Controls.Count == 0)
        {
            AddHint("当前页没有控件。");
        }
        else
        {
            foreach (var control in page.Controls)
            {
                AddHint(BindingSummary(control), 9.5);
            }
        }

        _buildingProperty = false;
    }

    // ────────────────────────────── 属性面板 ──────────────────────────────

    private void BuildPropertyPanel()
    {
        if (!_design) return;

        _buildingProperty = true;
        PropertyPanel.Children.Clear();

        if (_selected is null)
        {
            BuildPageProperties();
        }
        else
        {
            BuildControlProperties(_selected);
        }

        _buildingProperty = false;
    }

    private void BuildPageProperties()
    {
        var page = _layout.EnsurePage();
        _currentPage = page;

        AddSection($"页面 · {page.Name}");

        AddTextField("页面名称", page.Name, value =>
        {
            page.Name = value;
            UpdatePageHint();
        });

        AddNumberField("宽度", page.Width, value =>
        {
            page.Width = Math.Max(320, value);
            UpdatePageSurface();
        });

        AddNumberField("高度", page.Height, value =>
        {
            page.Height = Math.Max(240, value);
            UpdatePageSurface();
        });

        AddTextField("背景色", page.Background, value =>
        {
            page.Background = value;
            DesignSurface.Background = HmiVisuals.From(value)
                                       ?? HmiVisuals.Resource("CanvasBackdropBrush", Color.FromRgb(0x19, 0x21, 0x28));
        }, "#RRGGBB，留空使用主题背景");

        AddSection("布局");
        AddTextField("布局名称", _layout.Name, value =>
        {
            _layout.Name = value;
            UpdatePageHint();
        });
        AddCheckBox("绑定值变化时闪烁", _layout.HighlightChanges, value =>
        {
            _layout.HighlightChanges = value;
            HighlightToggle.IsChecked = value;
            ApplyHighlightSetting();
        });
        AddReadOnlyField("布局版本", $"v{_layout.Version}（程序支持 v{HmiDocument.CurrentVersion}）");
        AddReadOnlyField("程序版本", string.IsNullOrWhiteSpace(_layout.AppVersion)
            ? HmiLayoutStore.CurrentAppVersion
            : _layout.AppVersion);
        if (_layout.SavedAt is { } saved)
        {
            AddReadOnlyField("最近保存", saved.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        }

        foreach (var note in _layout.MigrationNotes)
        {
            AddHint("迁移：" + note, 9);
        }

        AddHint($"工作流：{_document.WorkflowName}");
        AddHint("布局按工作流自动保存在本机，可导出为 *.hmi.json 复用；导出文件带结构版本，升级后会自动迁移。");

        AddSection("页面操作");
        AddActionButton("新增页面", (_, _) => AddPage());
        AddActionButton("复制当前页", (_, _) => DuplicatePage());
        AddActionButton("删除当前页", (_, _) => DeletePage(), danger: true);
    }

    private void UpdatePageSurface()
    {
        if (_currentPage is null) return;

        DesignSurface.Width = _currentPage.Width;
        DesignSurface.Height = _currentPage.Height;

        foreach (var control in _currentPage.Controls)
        {
            control.X = Math.Clamp(control.X, 0, Math.Max(0, _currentPage.Width - control.Width));
            control.Y = Math.Clamp(control.Y, 0, Math.Max(0, _currentPage.Height - control.Height));
            UpdateItemBounds(control);
        }

        UpdatePageHint();
    }

    private void BuildControlProperties(HmiControlModel model)
    {
        AddSection($"控件 · {HmiControlCatalog.TitleOf(model.Kind)}");

        AddReadOnlyField("类型", HmiControlCatalog.TitleOf(model.Kind));
        AddTextField("名称", model.Name, value => model.Name = value);

        AddNumberField("X", model.X, value =>
        {
            model.X = Math.Max(0, value);
            UpdateItemBounds(model);
        });
        AddNumberField("Y", model.Y, value =>
        {
            model.Y = Math.Max(0, value);
            UpdateItemBounds(model);
        });
        AddNumberField("宽度", model.Width, value =>
        {
            model.Width = Math.Max(24, value);
            UpdateItemBounds(model);
        });
        AddNumberField("高度", model.Height, value =>
        {
            model.Height = Math.Max(18, value);
            UpdateItemBounds(model);
        });

        AddSection("外观");
        AddTextField("文本", model.Text, value =>
        {
            model.Text = value;
            RefreshAppearance(model);
        });
        AddNumberField("字体大小", model.FontSize, value =>
        {
            model.FontSize = value;
            RefreshAppearance(model);
        });
        AddTextField("前景色", model.Foreground, value =>
        {
            model.Foreground = value;
            RefreshAppearance(model);
        }, "#RRGGBB，留空使用主题色");
        AddTextField("背景色", model.Background, value =>
        {
            model.Background = value;
            RefreshAppearance(model);
        }, "#RRGGBB，留空使用主题色");

        switch (model.Kind)
        {
            case HmiControlKind.Slider:
                AddNumberField("最小值", model.MinValue, value => { model.MinValue = value; RefreshAppearance(model); });
                AddNumberField("最大值", model.MaxValue, value => { model.MaxValue = value; RefreshAppearance(model); });
                AddNumberField("步进", model.Step, value => { model.Step = value; RefreshAppearance(model); });
                AddIntegerField("小数位", model.Digits, value => { model.Digits = value; RefreshAppearance(model); });
                AddTextField("单位", model.Unit, value => { model.Unit = value; RefreshAppearance(model); });
                break;
            case HmiControlKind.ProgressBar:
                AddNumberField("最小值", model.MinValue, value => { model.MinValue = value; RefreshAppearance(model); });
                AddNumberField("最大值", model.MaxValue, value => { model.MaxValue = value; RefreshAppearance(model); });
                break;
            case HmiControlKind.NumberInput:
                AddIntegerField("小数位", model.Digits, value => model.Digits = value);
                AddCheckBox("只读", model.ReadOnly, value => { model.ReadOnly = value; RefreshAppearance(model); });
                break;
        }

        AddSection("绑定");
        BuildBindingEditor(model);

        AddSection("控件操作");
        AddActionButton("复制控件", (_, _) => DuplicateSelected());
        AddActionButton("删除控件", (_, _) => DeleteSelected(), danger: true);
    }

    private void BuildBindingEditor(HmiControlModel model)
    {
        var binding = model.Binding;

        AddChoiceField("方向", HmiChoices.Directions, binding.Direction.ToString(), key =>
        {
            binding.Direction = Enum.Parse<HmiBindingDirection>(key);
            if (binding.Direction == HmiBindingDirection.Input && binding.Source != HmiBindingSource.Parameter)
            {
                binding.Source = HmiBindingSource.Parameter;
            }

            BuildPropertyPanel();
        });

        if (binding.Direction == HmiBindingDirection.Command)
        {
            AddChoiceField("触发范围", HmiChoices.TriggerScopes, binding.TriggerScope.ToString(), key =>
            {
                binding.TriggerScope = Enum.Parse<HmiTriggerScope>(key);
                BuildPropertyPanel();
            });

            AddNodeField(binding, allowWorkflowOption: binding.TriggerScope == HmiTriggerScope.Workflow);
            AddHint(binding.TriggerScope == HmiTriggerScope.Workflow
                ? "点击按钮运行整个工作流。"
                : "点击按钮运行到绑定节点（包含上游）。");
            AddActionButton("清空绑定", (_, _) =>
            {
                binding.Clear();
                BuildPropertyPanel();
            });
            return;
        }

        AddChoiceField("来源", HmiChoices.Sources, binding.Source.ToString(), key =>
        {
            binding.Source = Enum.Parse<HmiBindingSource>(key);
            binding.Key = string.Empty;
            BuildPropertyPanel();
        });

        AddNodeField(binding, allowWorkflowOption: false);

        var node = _document.Nodes.FirstOrDefault(n => string.Equals(n.Id, binding.NodeId, StringComparison.Ordinal));

        if (binding.Source is HmiBindingSource.OutputPort or HmiBindingSource.Parameter or HmiBindingSource.Metric)
        {
            AddTextField("键（端口/参数/指标）", binding.Key, value => binding.Key = value);
            var keys = HmiBindingCatalog.KeysFor(node, binding.Source);
            if (keys.Count > 0)
            {
                AddChoiceField("可用键", keys, binding.Key, key =>
                {
                    binding.Key = key;
                    BuildPropertyPanel();
                });
            }

            if (binding.Source == HmiBindingSource.OutputPort)
            {
                AddHint("留空表示整个输出字典（表格控件常用）。");
            }
        }

        AddChoiceField("转换器", HmiChoices.Converters, binding.Converter.ToString(), key =>
        {
            binding.Converter = Enum.Parse<HmiValueConverterKind>(key);
        });

        AddTextField("前缀", binding.Prefix, value => binding.Prefix = value);
        AddTextField("后缀", binding.Suffix, value => binding.Suffix = value);

        if (binding.Direction == HmiBindingDirection.Input)
        {
            AddCheckBox("写回后自动运行", binding.AutoRun, value => binding.AutoRun = value);
        }

        AddHint($"当前绑定：{BindingSummary(model)}");

        AddActionButton("清空绑定", (_, _) =>
        {
            binding.Clear();
            BuildPropertyPanel();
        });
    }

    private void AddNodeField(HmiBinding binding, bool allowWorkflowOption)
    {
        var items = new List<NodeChoice>();
        if (allowWorkflowOption)
        {
            items.Add(new NodeChoice(string.Empty, "（整个流程）"));
        }
        else if (string.IsNullOrWhiteSpace(binding.NodeId))
        {
            items.Add(new NodeChoice(string.Empty, "（未指定）"));
        }

        items.AddRange(_document.Nodes.Select(n => new NodeChoice(n.Id, n.Name)));

        var selected = items.FirstOrDefault(i => string.Equals(i.Id, binding.NodeId, StringComparison.Ordinal))
                       ?? items[0];

        var combo = new ComboBox
        {
            ItemsSource = items,
            DisplayMemberPath = nameof(NodeChoice.Name),
            SelectedItem = selected,
            Height = 28,
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 7)
        };

        combo.SelectionChanged += (_, _) =>
        {
            if (_buildingProperty) return;
            if (combo.SelectedItem is not NodeChoice choice) return;

            binding.NodeId = choice.Id;
            binding.NodeName = string.IsNullOrWhiteSpace(choice.Id) ? string.Empty : choice.Name;
            BuildPropertyPanel();
        };

        PropertyPanel.Children.Add(LabeledBlock("节点", combo));
    }

    private string BindingSummary(HmiControlModel model)
    {
        var binding = model.Binding;
        if (HmiBindingCatalog.IsIncomplete(binding, model.Kind))
        {
            return $"{model.Name}：未完成绑定";
        }

        return binding.Direction switch
        {
            HmiBindingDirection.Command =>
                $"{model.Name}：命令 → " + (binding.TriggerScope == HmiTriggerScope.Workflow
                    ? "整个流程"
                    : $"运行到 {binding.NodeName}"),
            HmiBindingDirection.Input =>
                $"{model.Name}：输入 → {binding.NodeName}.{binding.Key}",
            _ => $"{model.Name}：显示 → {binding.NodeName}" +
                 (string.IsNullOrWhiteSpace(binding.Key) ? string.Empty : $".{binding.Key}")
        };
    }

    private void RefreshAppearance(HmiControlModel model)
    {
        if (_designViews.TryGetValue(model, out var view))
        {
            view.RefreshAppearance();
        }

        if (_runtimeViews.TryGetValue(model.Id, out var runtime))
        {
            runtime.RefreshAppearance();
        }
    }

    // ────────────────────────────── 属性字段控件 ──────────────────────────────

    private void AddSection(string title)
    {
        PropertyPanel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = HmiVisuals.Resource("AccentBrush", Color.FromRgb(0x5B, 0xD8, 0xE8)),
            Margin = new Thickness(0, 10, 0, 5)
        });
    }

    private void AddHint(string text, double fontSize = 9.5)
    {
        PropertyPanel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            Foreground = HmiVisuals.Resource("TextMutedBrush", Color.FromRgb(0x9B, 0xAB, 0xB6)),
            Margin = new Thickness(0, 0, 0, 5)
        });
    }

    private void AddReadOnlyField(string label, string value)
    {
        PropertyPanel.Children.Add(LabeledBlock(label, new TextBlock
        {
            Text = value,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = HmiVisuals.Resource("TextSecondaryBrush", Color.FromRgb(0xC3, 0xD0, 0xD9))
        }));
    }

    private void AddTextField(string label, string value, Action<string> onChange, string? hint = null)
    {
        var box = CreateTextBox(value);
        box.TextChanged += (_, _) =>
        {
            if (_buildingProperty) return;
            onChange(box.Text);
        };

        PropertyPanel.Children.Add(LabeledBlock(label, box, hint));
    }

    private void AddNumberField(string label, double value, Action<double> onChange)
    {
        var box = CreateTextBox(value.ToString("0.###", CultureInfo.InvariantCulture));
        box.TextChanged += (_, _) =>
        {
            if (_buildingProperty) return;
            if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                onChange(parsed);
            }
        };

        PropertyPanel.Children.Add(LabeledBlock(label, box));
    }

    private void AddIntegerField(string label, int value, Action<int> onChange)
    {
        var box = CreateTextBox(value.ToString(CultureInfo.InvariantCulture));
        box.TextChanged += (_, _) =>
        {
            if (_buildingProperty) return;
            if (int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                onChange(parsed);
            }
        };

        PropertyPanel.Children.Add(LabeledBlock(label, box));
    }

    private void AddChoiceField(string label, IReadOnlyList<HmiChoice> choices, string? selectedKey, Action<string> onChange)
    {
        var combo = new ComboBox
        {
            ItemsSource = choices,
            DisplayMemberPath = nameof(HmiChoice.Title),
            SelectedItem = choices.FirstOrDefault(c => string.Equals(c.Key, selectedKey, StringComparison.OrdinalIgnoreCase)),
            Height = 28,
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 7)
        };

        combo.SelectionChanged += (_, _) =>
        {
            if (_buildingProperty) return;
            if (combo.SelectedItem is HmiChoice choice)
            {
                onChange(choice.Key);
            }
        };

        PropertyPanel.Children.Add(LabeledBlock(label, combo));
    }

    private void AddCheckBox(string label, bool value, Action<bool> onChange)
    {
        var check = new CheckBox
        {
            Content = label,
            IsChecked = value,
            FontSize = 10.5,
            Margin = new Thickness(0, 0, 0, 7),
            Foreground = HmiVisuals.Resource("TextSecondaryBrush", Color.FromRgb(0xC3, 0xD0, 0xD9))
        };

        check.Checked += (_, _) => { if (!_buildingProperty) onChange(true); };
        check.Unchecked += (_, _) => { if (!_buildingProperty) onChange(false); };

        PropertyPanel.Children.Add(check);
    }

    private Button AddActionButton(string text, RoutedEventHandler onClick, bool danger = false)
    {
        var button = new Button
        {
            Content = text,
            Height = 28,
            FontSize = 10.5,
            Margin = new Thickness(0, 0, 0, 5)
        };

        if (Application.Current?.TryFindResource("MaterialDesignOutlinedButton") is Style style)
        {
            button.Style = style;
        }

        if (danger)
        {
            button.Foreground = HmiVisuals.Resource("DangerBrush", Color.FromRgb(0xEF, 0x53, 0x50));
        }

        button.Click += onClick;
        PropertyPanel.Children.Add(button);
        return button;
    }

    private TextBox CreateTextBox(string value)
    {
        var box = new TextBox
        {
            Text = value,
            MinHeight = 28,
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 7),
            VerticalContentAlignment = VerticalAlignment.Center
        };

        if (Application.Current?.TryFindResource("DarkTextBox") is Style style)
        {
            box.Style = style;
            box.Margin = new Thickness(0, 0, 0, 7);
        }

        return box;
    }

    private FrameworkElement LabeledBlock(string label, FrameworkElement field, string? hint = null)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 9.5,
            Foreground = HmiVisuals.Resource("TextMutedBrush", Color.FromRgb(0x9B, 0xAB, 0xB6)),
            Margin = new Thickness(0, 0, 0, 2)
        });
        panel.Children.Add(field);

        if (!string.IsNullOrWhiteSpace(hint))
        {
            panel.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 8.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = HmiVisuals.Resource("TextMutedBrush", Color.FromRgb(0x9B, 0xAB, 0xB6)),
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        return panel;
    }

    // ────────────────────────────── 控件/页面操作 ──────────────────────────────

    private void DuplicateSelected()
    {
        if (_selected is null || _currentPage is null) return;

        var clone = _selected.Clone();
        clone.Name = _selected.Name + " 副本";
        clone.X = Math.Min(_selected.X + 24, Math.Max(0, _currentPage.Width - clone.Width));
        clone.Y = Math.Min(_selected.Y + 24, Math.Max(0, _currentPage.Height - clone.Height));
        AddControl(clone);
    }

    private void DeleteSelected()
    {
        if (_selected is null || _currentPage is null) return;

        var model = _selected;
        _currentPage.Controls.Remove(model);

        if (_designItems.TryGetValue(model, out var host))
        {
            DesignCanvas.Children.Remove(host);
        }

        _designItems.Remove(model);
        _designFrames.Remove(model);
        _designViews.Remove(model);
        _selected = null;
        UpdatePageHint();
        Select(null);
        SetStatus("已删除控件。");
    }

    private void OnAddPageClick(object sender, RoutedEventArgs e) => AddPage();

    private void AddPage()
    {
        var page = new HmiPage { Name = $"页面{_layout.Pages.Count + 1}" };
        _layout.Pages.Add(page);
        _layout.SelectedPageIndex = _layout.Pages.Count - 1;
        _suppressPageEvent = true;
        PageTabs.SelectedIndex = _layout.SelectedPageIndex;
        _suppressPageEvent = false;
        _selected = null;
        RefreshPage();
        SetStatus($"已新增页面：{page.Name}");
    }

    private void DuplicatePage()
    {
        if (_currentPage is null) return;

        var copy = new HmiPage
        {
            Name = _currentPage.Name + " 副本",
            Width = _currentPage.Width,
            Height = _currentPage.Height,
            Background = _currentPage.Background
        };

        foreach (var control in _currentPage.Controls)
        {
            copy.Controls.Add(control.Clone());
        }

        _layout.Pages.Add(copy);
        _layout.SelectedPageIndex = _layout.Pages.Count - 1;
        _suppressPageEvent = true;
        PageTabs.SelectedIndex = _layout.SelectedPageIndex;
        _suppressPageEvent = false;
        _selected = null;
        RefreshPage();
        SetStatus($"已复制页面：{copy.Name}");
    }

    private void DeletePage()
    {
        if (_layout.Pages.Count <= 1)
        {
            SetStatus("至少保留一个页面。");
            return;
        }

        var page = _layout.EnsurePage();
        _layout.Pages.Remove(page);
        _layout.SelectedPageIndex = Math.Clamp(_layout.SelectedPageIndex, 0, _layout.Pages.Count - 1);
        _suppressPageEvent = true;
        PageTabs.SelectedIndex = _layout.SelectedPageIndex;
        _suppressPageEvent = false;
        _selected = null;
        RefreshPage();
        SetStatus("已删除当前页。");
    }

    // ────────────────────────────── 顶部工具栏 ──────────────────────────────

    private void OnApplyTemplateClick(object sender, RoutedEventArgs e)
    {
        if (TemplateBox.SelectedItem is not HmiTemplateItem template) return;

        if (_layout.Pages.Sum(p => p.Controls.Count) > 0)
        {
            var result = MessageBox.Show(
                $"应用模板“{template.Name}”会替换当前界面布局，是否继续？",
                "操作界面",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes) return;
        }

        _layout = template.Create(_document);
        _layout.WorkflowId = _document.WorkflowId;
        _layout.WorkflowName = _document.WorkflowName;
        _layout.EnsurePage();
        HighlightToggle.IsChecked = _layout.HighlightChanges;
        _selected = null;
        ReloadPages();
        RefreshPage();
        if (!_design) BuildRuntimePage();
        SaveLayout(silent: true);
        SetStatus($"已应用模板：{template.Name}");
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => SaveLayout(silent: false);

    private void SaveLayout(bool silent)
    {
        try
        {
            HmiLayoutStore.Save(_layout);
            if (!silent)
            {
                SetStatus($"布局已保存（v{HmiDocument.CurrentVersion} · {HmiLayoutStore.CurrentAppVersion}）：{HmiLayoutStore.DefaultPath(_layout.WorkflowId)}");
            }
        }
        catch (Exception ex)
        {
            SetStatus($"保存布局失败：{ex.Message}");
        }
    }

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入界面布局",
            Filter = "界面布局 (*.hmi.json)|*.hmi.json|JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            InitialDirectory = HmiLayoutStore.LayoutRoot
        };

        if (dialog.ShowDialog() != true) return;

        var document = HmiLayoutStore.Load(dialog.FileName);
        if (document is null)
        {
            var reason = string.IsNullOrWhiteSpace(HmiLayoutStore.LastError)
                ? "文件不是有效的界面布局。"
                : HmiLayoutStore.LastError;
            SetStatus($"导入失败：{reason}");
            return;
        }

        document.WorkflowId = _document.WorkflowId;
        document.WorkflowName = _document.WorkflowName;
        document.EnsurePage();
        _layout = document;
        HighlightToggle.IsChecked = _layout.HighlightChanges;
        _selected = null;
        ReloadPages();
        RefreshPage();
        if (!_design) BuildRuntimePage();
        SaveLayout(silent: true);

        var migrated = _layout.MigrationNotes.Count == 0
            ? string.Empty
            : $"（{string.Join("；", _layout.MigrationNotes)}）";
        SetStatus($"已导入布局 v{document.Version}{migrated}：{dialog.FileName}");
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        var safe = string.IsNullOrWhiteSpace(_layout.Name) ? "hmi" : _layout.Name;
        var dialog = new SaveFileDialog
        {
            Title = "导出界面布局",
            Filter = "界面布局 (*.hmi.json)|*.hmi.json|JSON 文件 (*.json)|*.json",
            DefaultExt = ".hmi.json",
            AddExtension = true,
            FileName = safe + ".hmi.json",
            InitialDirectory = HmiLayoutStore.LayoutRoot
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            HmiLayoutStore.Save(_layout, dialog.FileName);
            SetStatus($"已导出布局 v{HmiDocument.CurrentVersion}（程序 {HmiLayoutStore.CurrentAppVersion}）：{dialog.FileName}");
        }
        catch (Exception ex)
        {
            SetStatus($"导出失败：{ex.Message}");
        }
    }

    private void OnBindingManagerClick(object sender, RoutedEventArgs e)
    {
        var window = new HmiBindingManagerWindow(_layout, (page, control) =>
        {
            var index = _layout.Pages.IndexOf(page);
            if (index >= 0)
            {
                _layout.SelectedPageIndex = index;
                _suppressPageEvent = true;
                PageTabs.SelectedIndex = index;
                _suppressPageEvent = false;
            }

            RefreshPage();
            Select(control);
        })
        {
            Owner = this
        };

        window.ShowDialog();

        if (_design)
        {
            RefreshPage();
        }
        else
        {
            BuildRuntimePage();
        }
    }

    // ────────────────────────────── 辅助 ──────────────────────────────

    private void OnDocumentChanged(object? sender, EventArgs e)
    {
        var count = _document.Nodes.Count;
        if (count == _lastNodeCount) return;

        _lastNodeCount = count;
        if (_selected is not null && _design)
        {
            BuildPropertyPanel();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_design || e.Key != Key.Delete || _selected is null)
        {
            return;
        }

        if (Keyboard.FocusedElement is TextBox or ComboBox)
        {
            return;
        }

        DeleteSelected();
        e.Handled = true;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        SaveLayout(silent: true);
        _engine?.Dispose();
        _document.Changed -= OnDocumentChanged;
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private sealed record NodeChoice(string Id, string Name);
}