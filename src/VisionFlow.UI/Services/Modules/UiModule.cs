using Prism.Ioc;
using VisionFlow.UI.Services;
using VisionFlow.UI.ViewModels;
using VisionFlow.UI.Views;

namespace VisionFlow.UI.Services.Modules;

/// <summary>界面切片：ViewModels 与 Views 的注册。</summary>
public sealed class UiModule : IVisionFlowModule
{
    public string Name => "界面";

    public int Order => 40;

    public void Register(IContainerRegistry registry)
    {
        registry.RegisterSingleton<WorkflowEditorViewModel>();
        registry.RegisterSingleton<PaletteViewModel>();
        registry.RegisterSingleton<CanvasViewModel>();
        registry.RegisterSingleton<PropertyViewModel>();
        registry.RegisterSingleton<MonitorViewModel>();
        registry.RegisterSingleton<LogViewModel>();
        registry.RegisterSingleton<RunHistoryViewModel>();
        registry.RegisterSingleton<DashboardViewModel>();
        registry.RegisterSingleton<PerformanceViewModel>();
        registry.RegisterSingleton<AnnotationViewModel>();
        registry.RegisterSingleton<ShellViewModel>();
        registry.RegisterSingleton<ExternalTriggerService>();

        registry.RegisterSingleton<PaletteView>();
        registry.RegisterSingleton<CanvasView>();
        registry.RegisterSingleton<PropertyView>();
        registry.RegisterSingleton<EditorView>();
        registry.RegisterSingleton<MonitorView>();
        registry.RegisterSingleton<RunHistoryView>();
        registry.RegisterSingleton<LogView>();
        registry.RegisterSingleton<DashboardView>();
        registry.RegisterSingleton<PerformanceView>();
        registry.RegisterSingleton<AnnotationView>();
        registry.RegisterSingleton<ToolbarView>();
        registry.RegisterSingleton<ShellWindow>();
    }
}
