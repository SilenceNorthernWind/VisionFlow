using System.IO;
using System.Reflection;
using System.Windows;
using Prism.Ioc;
using VisionFlow.Algorithms.Nodes;
using VisionFlow.Algorithms.Services;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;
using VisionFlow.Data.Storage;

namespace VisionFlow.UI.Services.Modules;

/// <summary>算法切片：把每个节点类型注册进 DI 容器，并装配节点注册表与插件目录。</summary>
public sealed class AlgorithmsModule : IVisionFlowModule
{
    public string Name => "算法与插件";

    public int Order => 20;

    public void Register(IContainerRegistry registry)
    {
        var nodeTypes = typeof(ImageSourceNode).Assembly
            .GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false }
                        && typeof(IAlgorithmNode).IsAssignableFrom(t))
            .Select(t => (Type: t, Attribute: t.GetCustomAttribute<AlgorithmNodeAttribute>(false)))
            .Where(x => x.Attribute is not null && !string.IsNullOrWhiteSpace(x.Attribute.TypeKey))
            .ToList();

        // 每个节点以“类型键”注册到容器，节点构造函数可以按需注入服务。
        foreach (var (type, attribute) in nodeTypes)
        {
            registry.Register(typeof(IAlgorithmNode), type, attribute!.TypeKey);
        }

        var algorithmRegistry = new AlgorithmRegistry(key =>
        {
            try
            {
                return Application.Current is App app
                    ? app.Container.Resolve(typeof(IAlgorithmNode), key) as IAlgorithmNode
                    : null;
            }
            catch
            {
                return null;
            }
        });

        algorithmRegistry.ScanAssembly(typeof(ImageSourceNode).Assembly);

        string pluginDirectory;
        try
        {
            pluginDirectory = AppPaths.Plugins;
        }
        catch
        {
            pluginDirectory = Path.Combine(Path.GetTempPath(), "VisionFlow", "plugins");
        }

        try
        {
            algorithmRegistry.LoadPluginDirectory(pluginDirectory);
        }
        catch
        {
            // 插件目录不可用时保留内置节点。
        }

        registry.RegisterInstance<IAlgorithmRegistry>(algorithmRegistry);
        registry.RegisterInstance<IRunArtifactStore>(new OpenCvArtifactStore(SafeArtifactDirectory()));
    }

    private static string SafeArtifactDirectory()
    {
        try
        {
            return AppPaths.Artifacts;
        }
        catch
        {
            var directory = Path.Combine(Path.GetTempPath(), "VisionFlow", "artifacts");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }
}
