using System.Text.Json;
using System.Text.Json.Serialization;
using VisionFlow.Core.Models;

namespace VisionFlow.Sdk;

/// <summary>
/// 用代码搭建工作流，避免调用方直接接触内部模型。
/// 也可以完全跳过它，直接提供 .vflow.json 文件或 JSON 字符串。
/// </summary>
public sealed class VisionWorkflow
{
    internal WorkflowDefinition Definition { get; }

    private VisionWorkflow(WorkflowDefinition definition)
    {
        Definition = definition;
    }

    public string Id => Definition.Id;

    public string Name => Definition.Name;

    /// <summary>新建一个空工作流。</summary>
    public static VisionWorkflow Create(string name, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return new VisionWorkflow(new WorkflowDefinition
        {
            Name = name,
            Description = description
        });
    }

    /// <summary>载入已保存的工作流 JSON。</summary>
    public static VisionWorkflow Parse(string workflowJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowJson);

        WorkflowDefinition definition;
        try
        {
            definition = JsonSerializer.Deserialize<WorkflowDefinition>(workflowJson, SerializerOptions)
                         ?? throw new InvalidOperationException("工作流 JSON 解析结果为空。");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"工作流 JSON 解析失败：{ex.Message}", ex);
        }

        return new VisionWorkflow(definition);
    }

    /// <summary>载入 .vflow.json 文件。</summary>
    public static VisionWorkflow Load(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("找不到工作流文件。", filePath);
        }

        return Parse(File.ReadAllText(filePath));
    }

    /// <summary>添加一个节点并返回节点 Id。</summary>
    public string AddNode(string typeKey, string name, IReadOnlyDictionary<string, string>? parameters = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeKey);

        var node = new NodeDefinition
        {
            TypeKey = typeKey,
            Name = string.IsNullOrWhiteSpace(name) ? typeKey : name
        };

        if (parameters is not null)
        {
            foreach (var (key, value) in parameters)
            {
                node.Parameters[key] = value;
            }
        }

        node.X = 120 + Definition.Nodes.Count % 6 * 220;
        node.Y = 120 + Definition.Nodes.Count / 6 * 150;
        Definition.Nodes.Add(node);
        return node.Id;
    }

    /// <summary>给节点设置一个参数。</summary>
    public VisionWorkflow SetParameter(string nodeId, string key, string value)
    {
        var node = Definition.FindNode(nodeId) ?? throw new ArgumentException($"不存在节点 {nodeId}。", nameof(nodeId));
        node.Parameters[key] = value;
        return this;
    }

    /// <summary>
    /// 连线。<paramref name="targetPort"/> 为下游节点的输入端口名，
    /// <paramref name="sourcePort"/> 为上游节点的输出端口名。
    /// </summary>
    public VisionWorkflow Connect(string sourceNodeId, string targetNodeId, string targetPort, string sourcePort = "Image")
    {
        if (Definition.FindNode(sourceNodeId) is null)
        {
            throw new ArgumentException($"不存在节点 {sourceNodeId}。", nameof(sourceNodeId));
        }

        if (Definition.FindNode(targetNodeId) is null)
        {
            throw new ArgumentException($"不存在节点 {targetNodeId}。", nameof(targetNodeId));
        }

        Definition.Edges.Add(new EdgeDefinition
        {
            SourceNodeId = sourceNodeId,
            SourcePort = sourcePort,
            TargetNodeId = targetNodeId,
            TargetPort = targetPort
        });

        return this;
    }

    /// <summary>序列化为工作流 JSON，可直接保存为 .vflow.json。</summary>
    public string ToJson(bool indented = true)
        => JsonSerializer.Serialize(Definition, indented ? IndentedOptions : SerializerOptions);

    /// <summary>保存为 .vflow.json 文件。</summary>
    public void Save(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(filePath, ToJson());
    }

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static readonly JsonSerializerOptions IndentedOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
