using System.Windows;
using System.Windows.Threading;
using log4net;
using Prism.DryIoc;
using Prism.Ioc;
using VisionFlow.Data.Logging;
using VisionFlow.Data.Storage;
using VisionFlow.UI.Services;
using VisionFlow.UI.Services.Modules;
using VisionFlow.UI.ViewModels;
using VisionFlow.UI.Views;

namespace VisionFlow.UI;

public partial class App : PrismApplication
{
    protected override Window CreateShell() => Container.Resolve<ShellWindow>();

    protected override void OnStartup(StartupEventArgs e)
    {
        // 语言要在 Shell XAML 解析前确定，loc:Loc 绑定会读取共享实例。
        LocalizationService.Instance.Initialize();

        try
        {
            Log4NetBootstrapper.Initialize(AppPaths.Logs);
        }
        catch
        {
            // 日志目录不可写时仍允许启动。
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
            {
                TryLogError("未处理的后台异常。", exception);
            }
        };

        base.OnStartup(e);
    }

    protected override void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // 按垂直切片发现并装配模块：基础设施 → 算法 → 引擎 → 界面。
        // 新增模块只需实现 IVisionFlowModule，不必再改这里。
        VisionFlowModuleCatalog.RegisterAll(containerRegistry);
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();

        // 应用已保存的主题偏好（跟随系统时读取 Windows 个性化设置）。
        Container.Resolve<ThemeService>().Initialize();

        var editor = Container.Resolve<WorkflowEditorViewModel>();
        if (!editor.HasWorkflow)
        {
            // 首次启动载入内置示例，方便直接体验 DAG 运行与预览。
            editor.LoadSampleCommand.Execute();
        }

        _ = editor.InitializeAsync();
        _ = Container.Resolve<RunHistoryViewModel>().RefreshAsync();
        _ = Container.Resolve<DashboardViewModel>().RefreshAsync();

        TryLogInfo("VisionFlow 桌面端已启动。");
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        TryLogError("UI 线程未处理异常。", e.Exception);
        MessageBox.Show(
            $"发生未处理的异常：{e.Exception.Message}\n\n详细信息已写入日志文件。",
            "VisionFlow",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
    }

    private static void TryLogInfo(string message)
    {
        try
        {
            LogManager.GetLogger(typeof(App)).Info(message);
        }
        catch
        {
            // ignored
        }
    }

    private static void TryLogError(string message, Exception exception)
    {
        try
        {
            LogManager.GetLogger(typeof(App)).Error(message, exception);
        }
        catch
        {
            // ignored
        }
    }

}
