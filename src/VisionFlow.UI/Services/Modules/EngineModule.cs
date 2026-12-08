using Prism.Ioc;
using VisionFlow.Core.Runtime;
using VisionFlow.Engine;
using VisionFlow.Engine.Caching;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Services.Modules;

/// <summary>运行时切片：工作流引擎、缓存、文档与运行协调器。</summary>
public sealed class EngineModule : IVisionFlowModule
{
    public string Name => "运行引擎";

    public int Order => 30;

    public void Register(IContainerRegistry registry)
    {
        registry.RegisterSingleton<IIntermediateResultCache, FusionIntermediateResultCache>();
        registry.RegisterSingleton<WorkflowEngine>();
        registry.RegisterSingleton<WorkflowDocument>();
        registry.RegisterSingleton<WorkflowRuntimeCoordinator>();
    }
}
