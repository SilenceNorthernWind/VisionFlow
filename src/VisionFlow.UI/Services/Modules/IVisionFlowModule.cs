using System.Reflection;
using Prism.Ioc;

namespace VisionFlow.UI.Services.Modules;

/// <summary>
/// 垂直切片模块契约：每个模块只负责自己的服务、节点或界面的注册，
/// 由 <see cref="VisionFlowModuleCatalog"/> 统一发现并按 Order 装配。
/// </summary>
public interface IVisionFlowModule
{
    string Name { get; }

    int Order { get; }

    void Register(IContainerRegistry registry);
}

/// <summary>
/// 模块目录：扫描当前程序集中所有 IVisionFlowModule 实现并依次注册，
/// 新增模块只需实现接口，无需再修改 App.xaml.cs。
/// </summary>
public static class VisionFlowModuleCatalog
{
    public static IReadOnlyList<IVisionFlowModule> Discover()
    {
        var assembly = typeof(VisionFlowModuleCatalog).Assembly;

        return assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false }
                        && typeof(IVisionFlowModule).IsAssignableFrom(t)
                        && t.GetConstructor(Type.EmptyTypes) is not null)
            .Select(t =>
            {
                try
                {
                    return Activator.CreateInstance(t) as IVisionFlowModule;
                }
                catch
                {
                    return null;
                }
            })
            .Where(m => m is not null)
            .Cast<IVisionFlowModule>()
            .OrderBy(m => m.Order)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ToList();
    }

    public static void RegisterAll(IContainerRegistry registry)
    {
        foreach (var module in Discover())
        {
            module.Register(registry);
        }
    }
}
