using System.Reflection;
using System.Runtime.Loader;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Services;

/// <summary>
/// NodeNetwork 节点注册表。线程安全，支持内置程序集扫描与外部插件目录热加载。
/// </summary>
public sealed class AlgorithmRegistry : IAlgorithmRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, NodeTypeDescriptor> _descriptors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Type> _types = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, IAlgorithmNode?>? _factory;

    /// <param name="factory">按类型键从依赖注入容器创建节点；为空时退回 Activator。</param>
    public AlgorithmRegistry(Func<string, IAlgorithmNode?>? factory = null)
    {
        _factory = factory;
    }

    public IReadOnlyList<NodeTypeDescriptor> Types
    {
        get
        {
            lock (_sync)
            {
                return _descriptors.Values
                    .OrderBy(d => d.Category)
                    .ThenBy(d => d.DisplayName)
                    .ToList();
            }
        }
    }

    public NodeTypeDescriptor? Find(string typeKey)
    {
        if (string.IsNullOrWhiteSpace(typeKey)) return null;
        lock (_sync)
        {
            return _descriptors.TryGetValue(typeKey, out var descriptor) ? descriptor : null;
        }
    }

    public IAlgorithmNode? Create(string typeKey)
    {
        if (string.IsNullOrWhiteSpace(typeKey))
        {
            return null;
        }

        var fromContainer = _factory?.Invoke(typeKey);
        if (fromContainer is not null)
        {
            return fromContainer;
        }

        Type? type;
        lock (_sync)
        {
            _types.TryGetValue(typeKey, out type);
        }

        return type is null ? null : Activator.CreateInstance(type) as IAlgorithmNode;
    }

    public void Register(Type nodeType)
    {
        if (nodeType is null || nodeType.IsAbstract || nodeType.IsInterface)
        {
            return;
        }

        if (!typeof(IAlgorithmNode).IsAssignableFrom(nodeType))
        {
            return;
        }

        var attribute = nodeType.GetCustomAttribute<AlgorithmNodeAttribute>(false);
        if (attribute is null || string.IsNullOrWhiteSpace(attribute.TypeKey))
        {
            return;
        }

        IAlgorithmNode? prototype;
        try
        {
            prototype = Activator.CreateInstance(nodeType) as IAlgorithmNode;
        }
        catch
        {
            return;
        }

        if (prototype is null) return;

        lock (_sync)
        {
            // 视觉类模块统一折叠为“结构化结果”端口：ROI、中心点、角度、分数、指标都在一个对象里。
            VisionResultPorts.Decorate(prototype.Descriptor);
            _descriptors[attribute.TypeKey] = prototype.Descriptor;
            _types[attribute.TypeKey] = nodeType;
        }
    }

    public void ScanAssembly(Assembly assembly)
    {
        if (assembly is null) return;

        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
        }
        catch
        {
            return;
        }

        foreach (var type in types.Where(t => t.IsClass && !t.IsAbstract))
        {
            Register(type);
        }
    }

    public int LoadPluginDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return 0;
        }

        var before = Count;
        foreach (var file in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(file));
                ScanAssembly(assembly);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"加载插件失败 {file}: {ex.Message}");
            }
        }

        return Count - before;
    }

    public int Count
    {
        get { lock (_sync) return _descriptors.Count; }
    }
}
