namespace VisionFlow.Core.Algorithms;

/// <summary>
/// 标记算法节点类型，TypeKey 是工作流 JSON 中持久化的唯一标识。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AlgorithmNodeAttribute : Attribute
{
    public AlgorithmNodeAttribute(string typeKey)
    {
        TypeKey = typeKey;
    }

    public string TypeKey { get; }
}
