using System.Reflection;
using VisionFlow.Core.Models;

namespace VisionFlow.Core.Abstractions;

/// <summary>算法节点契约。插件只需实现此接口并标记 AlgorithmNodeAttribute。</summary>
public interface IAlgorithmNode
{
    NodeTypeDescriptor Descriptor { get; }

    Task<NodeResult> ExecuteAsync(NodeExecutionContext context);
}

/// <summary>
/// 节点网络注册表：内置算法从程序集扫描，第三方插件从 Plugins 目录加载。
/// </summary>
public interface IAlgorithmRegistry
{
    IReadOnlyList<NodeTypeDescriptor> Types { get; }

    NodeTypeDescriptor? Find(string typeKey);

    IAlgorithmNode? Create(string typeKey);

    void Register(Type nodeType);

    void ScanAssembly(Assembly assembly);

    int LoadPluginDirectory(string directory);
}
