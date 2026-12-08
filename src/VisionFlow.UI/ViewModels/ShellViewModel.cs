using System.Collections.ObjectModel;
using System.Windows;
using Prism.Commands;
using Prism.Mvvm;
using VisionFlow.Core.Abstractions;
using VisionFlow.UI.Localization;
using VisionFlow.UI.Services;
using VisionFlow.UI.Views;

namespace VisionFlow.UI.ViewModels;

/// <summary>平台外壳：左侧导航、顶部工具栏、底部状态栏与各功能页。</summary>
public sealed class ShellViewModel : BindableBase
{
    private readonly WorkflowRuntimeCoordinator _coordinator;
    private readonly IAlgorithmRegistry _registry;
    private readonly ThemeService _themeService;
    private readonly ExternalTriggerService _triggerService;
    private NavItem _selectedNav;
    private object? _currentView;
    private ThemeOption _selectedTheme;
    private string _triggerProtocol = "TCP";
    private int _triggerPort = 9100;
    private string _triggerStatus = Loc.T("shell.trigger.idle");

    public ShellViewModel(
        WorkflowEditorViewModel editor,
        CanvasViewModel canvas,
        MonitorViewModel monitor,
        RunHistoryViewModel history,
        LogViewModel log,
        DashboardViewModel dashboard,
        PerformanceViewModel performance,
        WorkflowRuntimeCoordinator coordinator,
        IAlgorithmRegistry registry,
        ThemeService themeService,
        ExternalTriggerService triggerService,
        EditorView editorView,
        MonitorView monitorView,
        RunHistoryView historyView,
        LogView logView,
        DashboardView dashboardView,
        PerformanceView performanceView,
        AnnotationView annotationView)
    {
        Editor = editor;
        Canvas = canvas;
        Monitor = monitor;
        History = history;
        Log = log;
        Dashboard = dashboard;
        Performance = performance;
        _coordinator = coordinator;
        _registry = registry;
        _themeService = themeService;
        _triggerService = triggerService;

        ThemeOptions = new[]
        {
            new ThemeOption(AppTheme.System),
            new ThemeOption(AppTheme.Dark),
            new ThemeOption(AppTheme.Light)
        };

        _selectedTheme = ThemeOptions.FirstOrDefault(o => o.Mode == _themeService.Mode) ?? ThemeOptions[0];

        NavItems = new ObservableCollection<NavItem>
        {
            new("nav.editor", "VectorPolyline", editorView),
            new("nav.monitor", "ChartLine", monitorView),
            new("nav.history", "History", historyView),
            new("nav.log", "FormatListBulleted", logView),
            new("nav.performance", "ChartTimelineVariantShimmer", performanceView),
            new("nav.annotation", "TagMultipleOutline", annotationView),
            new("nav.dashboard", "ViewDashboardOutline", dashboardView)
        };

        NavigateCommand = new DelegateCommand<NavItem?>(Navigate);
        ToggleTriggerCommand = new DelegateCommand(ToggleExternalTrigger);
        CycleThemeCommand = new DelegateCommand(CycleTheme);
        ToggleLanguageCommand = new DelegateCommand(() => LocalizationService.Instance.ToggleLanguage());
        _selectedNav = NavItems[0];
        CurrentView = _selectedNav.View;

        LocalizationService.Instance.LanguageChanged += (_, _) => OnLanguageChanged();
        _triggerService.Triggered += OnExternalTrigger;
        _coordinator.StateChanged += (_, _) => RaiseRuntimeState();
        Editor.Document.Changed += (_, _) =>
        {
            RaisePropertyChanged(nameof(DocumentTitle));
            RaisePropertyChanged(nameof(NodeCountText));
        };
    }

    public WorkflowEditorViewModel Editor { get; }

    public CanvasViewModel Canvas { get; }

    public MonitorViewModel Monitor { get; }

    public RunHistoryViewModel History { get; }

    public LogViewModel Log { get; }

    public DashboardViewModel Dashboard { get; }

    public PerformanceViewModel Performance { get; }

    public ObservableCollection<NavItem> NavItems { get; }

    public IReadOnlyList<ThemeOption> ThemeOptions { get; }

    public ThemeOption SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (value is null || !SetProperty(ref _selectedTheme, value)) return;
            _themeService.SetMode(value.Mode);
            RaisePropertyChanged(nameof(ThemeLabel));
            RaisePropertyChanged(nameof(ThemeIcon));
        }
    }

    /// <summary>左侧导航顶部眼睛按钮：单击循环切换 跟随系统 / 深色 / 浅色。</summary>
    public DelegateCommand CycleThemeCommand { get; }

    public string ThemeLabel => Loc.T("theme.label", _selectedTheme.Name);

    public DelegateCommand ToggleLanguageCommand { get; }

    /// <summary>语言按钮上的短标签：中文界面显示“EN”，英文界面显示“中”。</summary>
    public string LanguageToggleText => LocalizationService.Instance.IsEnglish ? "中" : "EN";

    public string LanguageToolTip => Loc.T("toolbar.language");

    public string ThemeIcon => _selectedTheme.Mode switch
    {
        AppTheme.Dark => "WeatherNight",
        AppTheme.Light => "WeatherSunny",
        _ => "ThemeLightDark"
    };

    public DelegateCommand<NavItem?> NavigateCommand { get; }

    public DelegateCommand ToggleTriggerCommand { get; }

    public IReadOnlyList<string> TriggerProtocols { get; } = new[] { "TCP", "UDP" };

    public string TriggerProtocol
    {
        get => _triggerProtocol;
        set => SetProperty(ref _triggerProtocol, value);
    }

    public int TriggerPort
    {
        get => _triggerPort;
        set => SetProperty(ref _triggerPort, Math.Clamp(value, 1, 65535));
    }

    public bool TriggerEnabled => _triggerService.IsRunning;

    public string TriggerStatus
    {
        get => _triggerStatus;
        private set => SetProperty(ref _triggerStatus, value);
    }

    public NavItem SelectedNav
    {
        get => _selectedNav;
        set
        {
            if (value is null || !SetProperty(ref _selectedNav, value)) return;

            CurrentView = value.View;
            RaisePropertyChanged(nameof(CurrentPageTitle));
            RaisePropertyChanged(nameof(CurrentPageSubtitle));
            OnPageActivated(value);
        }
    }

    public object? CurrentView
    {
        get => _currentView;
        private set => SetProperty(ref _currentView, value);
    }

    public string CurrentPageTitle => SelectedNav.Title;

    public string CurrentPageSubtitle => SelectedNav.Subtitle;

    public string DocumentTitle => Editor.DocumentTitle;

    public string NodeCountText => Editor.NodeCountText;

    public string PluginCountText => Loc.T("shell.plugin.count",
        _registry.Types.Count,
        _registry.Types.Select(t => t.Category).Distinct().Count());

    public string StatusText => Editor.StatusText;

    public string StatusMessage => Editor.StatusMessage;

    public double Progress => Editor.Progress;

    public bool IsRunning => Editor.IsRunning;

    public bool IsPaused => Editor.IsPaused;

    public string ApplicationTitle => Loc.T("app.title");

    private void ToggleExternalTrigger()
    {
        if (_triggerService.IsRunning)
        {
            _triggerService.Stop();
            TriggerStatus = Loc.T("shell.trigger.idle");
            RaisePropertyChanged(nameof(TriggerEnabled));
            return;
        }

        try
        {
            _triggerService.Start(TriggerProtocol, TriggerPort);
            TriggerStatus = _triggerService.Status;
        }
        catch (Exception ex)
        {
            TriggerStatus = Loc.T("shell.trigger.startfail", ex.Message);
        }

        RaisePropertyChanged(nameof(TriggerEnabled));
    }

    private void OnExternalTrigger(object? sender, ExternalTriggerEventArgs args)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.BeginInvoke(new Action(() =>
        {
            if (Editor.IsRunning)
            {
                TriggerStatus = Loc.T("shell.trigger.ignored", args.Protocol, args.Remote);
                return;
            }

            TriggerStatus = Loc.T("shell.trigger.received", args.Protocol, args.Message);
            _ = Editor.RunAsync();
        }));
    }

    private void CycleTheme()
    {
        var index = -1;
        for (var i = 0; i < ThemeOptions.Count; i++)
        {
            if (ThemeOptions[i].Mode == _selectedTheme.Mode)
            {
                index = i;
                break;
            }
        }

        SelectedTheme = ThemeOptions[(index + 1) % ThemeOptions.Count];
    }

    private void Navigate(NavItem? item)
    {
        if (item is not null)
        {
            SelectedNav = item;
        }
    }

    private void OnPageActivated(NavItem item)
    {
        switch (item.Key)
        {
            case "nav.monitor":
                Monitor.Refresh();
                break;
            case "nav.history":
                _ = History.RefreshAsync();
                break;
            case "nav.performance":
                Performance.Refresh();
                break;
            case "nav.dashboard":
                _ = Dashboard.RefreshAsync();
                break;
        }
    }

    private void OnLanguageChanged()
    {
        foreach (var item in NavItems)
        {
            item.Refresh();
        }

        RaisePropertyChanged(nameof(ApplicationTitle));
        RaisePropertyChanged(nameof(ThemeLabel));
        RaisePropertyChanged(nameof(PluginCountText));
        RaisePropertyChanged(nameof(LanguageToggleText));
        RaisePropertyChanged(nameof(LanguageToolTip));
        RaisePropertyChanged(nameof(CurrentPageTitle));
        RaisePropertyChanged(nameof(CurrentPageSubtitle));
        RaisePropertyChanged(nameof(TriggerStatus));
        RaiseRuntimeState();
    }

    private void RaiseRuntimeState()
    {
        RaisePropertyChanged(nameof(StatusText));
        RaisePropertyChanged(nameof(StatusMessage));
        RaisePropertyChanged(nameof(Progress));
        RaisePropertyChanged(nameof(IsRunning));
        RaisePropertyChanged(nameof(IsPaused));
        RaisePropertyChanged(nameof(DocumentTitle));
    }
}

public sealed class ThemeOption
{
    public ThemeOption(AppTheme mode) => Mode = mode;

    public AppTheme Mode { get; }

    public string Name => Mode switch
    {
        AppTheme.Dark => Loc.T("theme.dark"),
        AppTheme.Light => Loc.T("theme.light"),
        _ => Loc.T("theme.system")
    };
}
