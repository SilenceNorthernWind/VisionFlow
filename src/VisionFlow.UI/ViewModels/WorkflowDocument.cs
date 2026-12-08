using System.Collections.ObjectModel;
using System.Text.Json;
using Prism.Mvvm;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Models;

namespace VisionFlow.UI.ViewModels;

/// <summary>
/// 当前编辑中的工作流文档。节点/连线的 ObservableCollection 与 WorkflowDefinition 双向同步，
/// 画布、属性面板、运行服务共享同一个单例文档。
/// </summary>
public sealed class WorkflowDocument : BindableBase
{
    private const int UndoLimit = 40;
    private readonly IAlgorithmRegistry _registry;
    private readonly List<NodeViewModel> _selectedNodes = new();
    private readonly List<WorkflowDefinition> _undoStack = new();
    private WorkflowDefinition _definition = new();
    private NodeViewModel? _selectedNode;
    private ConnectionViewModel? _selectedConnection;
    private bool _isDirty;

    public WorkflowDocument(IAlgorithmRegistry registry)
    {
        _registry = registry;
        _definition = new WorkflowDefinition
        {
            Name = "未命名流程",
            Description = "从左侧节点工具箱拖入算法节点，连接端口后运行。"
        };
    }

    public ObservableCollection<NodeViewModel> Nodes { get; } = new();

    public ObservableCollection<ConnectionViewModel> Connections { get; } = new();

    public WorkflowDefinition Definition => _definition;

    public string WorkflowId => _definition.Id;

    public string WorkflowName
    {
        get => _definition.Name;
        set
        {
            if (_definition.Name == value) return;
            _definition.Name = value;
            RaisePropertyChanged();
            MarkDirty();
        }
    }

    public string? FilePath { get; set; }

    public bool IsDirty
    {
        get => _isDirty;
        private set => SetProperty(ref _isDirty, value);
    }

    public NodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (value is null)
            {
                if (_selectedNode is null && _selectedNodes.Count == 0) return;

                foreach (var node in Nodes)
                {
                    node.IsSelected = false;
                }

                _selectedNodes.Clear();
                _selectedNode = null;
                RaisePropertyChanged();
                SelectedNodeChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (ReferenceEquals(_selectedNode, value) && _selectedNodes.Count == 1) return;

            foreach (var node in Nodes)
            {
                node.IsSelected = ReferenceEquals(node, value);
            }

            _selectedNodes.Clear();
            _selectedNodes.Add(value);
            _selectedNode = value;
            RaisePropertyChanged();

            if (_selectedConnection is not null)
            {
                _selectedConnection.IsSelected = false;
                _selectedConnection = null;
                RaisePropertyChanged(nameof(SelectedConnection));
                SelectedConnectionChanged?.Invoke(this, EventArgs.Empty);
            }

            SelectedNodeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>画布框选产生的多选集合，SelectedNode 为其中的主节点。</summary>
    public IReadOnlyList<NodeViewModel> SelectedNodes => _selectedNodes;

    public bool CanUndo => _undoStack.Count > 0;

    public event EventHandler? UndoStateChanged;

    public void SelectNodes(IEnumerable<NodeViewModel> nodes, NodeViewModel? primary = null)
    {
        var list = nodes.Where(Nodes.Contains).Distinct().ToList();

        foreach (var node in Nodes)
        {
            node.IsSelected = list.Contains(node);
        }

        _selectedNodes.Clear();
        _selectedNodes.AddRange(list);

        var next = primary is not null && list.Contains(primary) ? primary : list.FirstOrDefault();
        if (!ReferenceEquals(_selectedNode, next))
        {
            _selectedNode = next;
            RaisePropertyChanged(nameof(SelectedNode));
            SelectedNodeChanged?.Invoke(this, EventArgs.Empty);
        }

        if (_selectedConnection is not null)
        {
            _selectedConnection.IsSelected = false;
            _selectedConnection = null;
            RaisePropertyChanged(nameof(SelectedConnection));
            SelectedConnectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public ConnectionViewModel? SelectedConnection
    {
        get => _selectedConnection;
        set
        {
            if (!SetProperty(ref _selectedConnection, value)) return;

            foreach (var connection in Connections)
            {
                connection.IsSelected = ReferenceEquals(connection, value);
            }

            if (value is not null)
            {
                SelectedNode = null;
            }

            SelectedConnectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? SelectedNodeChanged;

    public event EventHandler? SelectedConnectionChanged;

    public event EventHandler? Changed;

    public event EventHandler<string>? ValidationMessage;

    public void Load(WorkflowDefinition definition, bool clearUndo = true)
    {
        _definition = definition ?? new WorkflowDefinition();

        if (clearUndo && _undoStack.Count > 0)
        {
            _undoStack.Clear();
            UndoStateChanged?.Invoke(this, EventArgs.Empty);
        }

        foreach (var node in Nodes)
        {
            node.Moved -= OnNodeMoved;
        }

        Nodes.Clear();
        Connections.Clear();
        SelectedConnection = null;
        SelectedNode = null;
        _selectedNodes.Clear();

        var map = new Dictionary<string, NodeViewModel>(StringComparer.Ordinal);

        foreach (var nodeDefinition in _definition.Nodes)
        {
            var descriptor = _registry.Find(nodeDefinition.TypeKey);
            if (descriptor is null)
            {
                descriptor = new NodeTypeDescriptor
                {
                    TypeKey = nodeDefinition.TypeKey,
                    DisplayName = string.IsNullOrWhiteSpace(nodeDefinition.Name) ? nodeDefinition.TypeKey : nodeDefinition.Name,
                    Category = "未加载",
                    Description = "当前未加载该节点类型的插件，连线与执行不可用。",
                    Icon = "AlertCircleOutline",
                    AccentColor = "#EF5350"
                };
                ValidationMessage?.Invoke(this, $"节点类型未注册：{nodeDefinition.TypeKey}");
            }

            var vm = new NodeViewModel(nodeDefinition, descriptor, MarkDirty);
            vm.Moved += OnNodeMoved;
            Nodes.Add(vm);
            map[nodeDefinition.Id] = vm;
        }

        foreach (var edge in _definition.Edges)
        {
            if (!map.TryGetValue(edge.SourceNodeId, out var source)
                || !map.TryGetValue(edge.TargetNodeId, out var target))
            {
                continue;
            }

            var sourcePort = source.Outputs.FirstOrDefault(p => string.Equals(p.Name, edge.SourcePort, StringComparison.OrdinalIgnoreCase));
            var targetPort = target.Inputs.FirstOrDefault(p => string.Equals(p.Name, edge.TargetPort, StringComparison.OrdinalIgnoreCase));

            if (sourcePort is null || targetPort is null)
            {
                ValidationMessage?.Invoke(this, $"连线端口不存在：{edge.SourcePort} → {edge.TargetPort}");
                continue;
            }

            Connections.Add(new ConnectionViewModel(edge, source, sourcePort, target, targetPort));
        }

        IsDirty = false;
        RaisePropertyChanged(nameof(WorkflowName));
        RaisePropertyChanged(nameof(WorkflowId));
        RaisePropertyChanged(nameof(IsDirty));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public NodeViewModel AddNode(NodeTypeDescriptor type, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(type);

        PushUndo();

        var model = new NodeDefinition
        {
            TypeKey = type.TypeKey,
            Name = CreateUniqueName(type.DisplayName),
            X = Math.Max(0, x),
            Y = Math.Max(0, y)
        };

        foreach (var parameter in type.Parameters)
        {
            model.Parameters[parameter.Key] = parameter.DefaultValue;
        }

        var vm = new NodeViewModel(model, type, MarkDirty);
        vm.Moved += OnNodeMoved;
        Nodes.Add(vm);
        SelectedNode = vm;
        MarkDirty();
        return vm;
    }

    /// <summary>同名节点自动追加序号：名称、名称1、名称2……便于在画布与结果面板中区分。</summary>
    private string CreateUniqueName(string baseName)
    {
        var name = string.IsNullOrWhiteSpace(baseName) ? "节点" : baseName.Trim();
        var existing = Nodes.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!existing.Contains(name))
        {
            return name;
        }

        for (var index = 1; ; index++)
        {
            var candidate = $"{name}{index}";
            if (!existing.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    public void RemoveNode(NodeViewModel node)
    {
        if (!Nodes.Contains(node)) return;

        PushUndo();
        RemoveNodeCore(node);
    }

    /// <summary>批量删除时由调用方统一压入一次撤销快照。</summary>
    public void RemoveNodeWithoutUndo(NodeViewModel node)
    {
        if (!Nodes.Contains(node)) return;
        RemoveNodeCore(node);
    }

    private void RemoveNodeCore(NodeViewModel node)
    {
        foreach (var connection in Connections.Where(c => c.Source == node || c.Target == node).ToList())
        {
            if (ReferenceEquals(SelectedConnection, connection))
            {
                SelectedConnection = null;
            }

            Connections.Remove(connection);
        }

        node.Moved -= OnNodeMoved;
        Nodes.Remove(node);

        if (ReferenceEquals(SelectedNode, node))
        {
            SelectedNode = null;
        }

        MarkDirty();
    }

    public void RemoveConnection(ConnectionViewModel connection)
    {
        if (!Connections.Contains(connection)) return;

        PushUndo();
        Connections.Remove(connection);

        if (ReferenceEquals(SelectedConnection, connection))
        {
            SelectedConnection = null;
        }

        MarkDirty();
    }

    public ConnectionViewModel? Connect(
        NodeViewModel source,
        PortViewModel sourcePort,
        NodeViewModel target,
        PortViewModel targetPort)
    {
        if (ReferenceEquals(source, target))
        {
            ValidationMessage?.Invoke(this, "不能连接节点自身。");
            return null;
        }

        if (sourcePort.IsInput || !targetPort.IsInput)
        {
            ValidationMessage?.Invoke(this, "请从输出端口连接到输入端口。");
            return null;
        }

        if (!IsTypeCompatible(sourcePort.Descriptor.DataType, targetPort.Descriptor.DataType))
        {
            ValidationMessage?.Invoke(this, $"端口类型不兼容：{sourcePort.Descriptor.DataType} → {targetPort.Descriptor.DataType}");
            return null;
        }

        if (Connections.Any(c =>
                c.SourceNodeId == source.Id
                && c.TargetNodeId == target.Id
                && string.Equals(c.SourcePort.Name, sourcePort.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.TargetPort.Name, targetPort.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (Connections.Any(c =>
                c.TargetNodeId == target.Id
                && string.Equals(c.TargetPort.Name, targetPort.Name, StringComparison.OrdinalIgnoreCase)))
        {
            ValidationMessage?.Invoke(this, $"输入端口“{targetPort.DisplayName}”已经连接，请先断开。");
            return null;
        }

        if (WouldCreateCycle(source.Id, target.Id))
        {
            ValidationMessage?.Invoke(this, "该连线会形成环，已阻止。");
            return null;
        }

        var edge = new EdgeDefinition
        {
            SourceNodeId = source.Id,
            SourcePort = sourcePort.Name,
            TargetNodeId = target.Id,
            TargetPort = targetPort.Name
        };

        PushUndo();

        var connection = new ConnectionViewModel(edge, source, sourcePort, target, targetPort);
        Connections.Add(connection);
        MarkDirty();
        return connection;
    }

    public WorkflowDefinition BuildDefinition()
    {
        _definition.Nodes = Nodes.Select(n => n.Model).ToList();
        _definition.Edges = Connections.Select(c => c.Model).ToList();
        _definition.UpdatedAt = DateTimeOffset.Now;
        return _definition;
    }

    public void ResetRunStates()
    {
        foreach (var node in Nodes)
        {
            node.ResetRunState();
        }
    }

    public void MarkDirty()
    {
        IsDirty = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void MarkClean()
    {
        if (!IsDirty) return;
        IsDirty = false;
        RaisePropertyChanged(nameof(IsDirty));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>在结构性修改（增删节点/连线、拖动、粘贴）前记录撤销快照。</summary>
    public void PushUndo()
    {
        _undoStack.Add(BuildDefinition().Clone());
        if (_undoStack.Count > UndoLimit)
        {
            _undoStack.RemoveAt(0);
        }

        UndoStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Undo()
    {
        if (_undoStack.Count == 0) return;

        var snapshot = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        Load(snapshot, clearUndo: false);
        MarkDirty();
        UndoStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>复制当前选中的节点及其内部连线，返回脱离文档的深拷贝。</summary>
    public (List<NodeDefinition> Nodes, List<EdgeDefinition> Edges) CaptureSelection()
    {
        var nodes = _selectedNodes.Count > 0
            ? _selectedNodes.ToList()
            : SelectedNode is null ? new List<NodeViewModel>() : new List<NodeViewModel> { SelectedNode };

        if (nodes.Count == 0)
        {
            return (new List<NodeDefinition>(), new List<EdgeDefinition>());
        }

        var ids = nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var nodeCopies = nodes
            .Select(n => JsonSerializer.Deserialize<NodeDefinition>(JsonSerializer.Serialize(n.Model))!)
            .ToList();

        var edgeCopies = Connections
            .Where(c => ids.Contains(c.SourceNodeId) && ids.Contains(c.TargetNodeId))
            .Select(c => new EdgeDefinition
            {
                SourceNodeId = c.SourceNodeId,
                SourcePort = c.SourcePort.Name,
                TargetNodeId = c.TargetNodeId,
                TargetPort = c.TargetPort.Name
            })
            .ToList();

        return (nodeCopies, edgeCopies);
    }

    /// <summary>把剪贴板中的节点与内部连线粘贴到当前文档并自动选中。</summary>
    public IReadOnlyList<NodeViewModel> PasteNodes(
        IReadOnlyList<NodeDefinition> nodes,
        IReadOnlyList<EdgeDefinition> edges,
        double offsetX = 36,
        double offsetY = 36)
    {
        if (nodes.Count == 0) return Array.Empty<NodeViewModel>();

        PushUndo();

        var map = new Dictionary<string, NodeViewModel>(StringComparer.Ordinal);
        var created = new List<NodeViewModel>();

        foreach (var node in nodes)
        {
            var clone = JsonSerializer.Deserialize<NodeDefinition>(JsonSerializer.Serialize(node))!;
            clone.Id = Guid.NewGuid().ToString("N");
            clone.X += offsetX;
            clone.Y += offsetY;

            var descriptor = _registry.Find(clone.TypeKey);
            if (descriptor is null)
            {
                ValidationMessage?.Invoke(this, $"节点类型未注册，已跳过粘贴：{clone.TypeKey}");
                continue;
            }

            var vm = new NodeViewModel(clone, descriptor, MarkDirty);
            vm.Moved += OnNodeMoved;
            Nodes.Add(vm);
            map[node.Id] = vm;
            created.Add(vm);
        }

        foreach (var edge in edges)
        {
            if (!map.TryGetValue(edge.SourceNodeId, out var source)
                || !map.TryGetValue(edge.TargetNodeId, out var target))
            {
                continue;
            }

            var sourcePort = source.Outputs.FirstOrDefault(p => string.Equals(p.Name, edge.SourcePort, StringComparison.OrdinalIgnoreCase));
            var targetPort = target.Inputs.FirstOrDefault(p => string.Equals(p.Name, edge.TargetPort, StringComparison.OrdinalIgnoreCase));
            if (sourcePort is null || targetPort is null) continue;

            var newEdge = new EdgeDefinition
            {
                SourceNodeId = source.Id,
                SourcePort = sourcePort.Name,
                TargetNodeId = target.Id,
                TargetPort = targetPort.Name
            };

            Connections.Add(new ConnectionViewModel(newEdge, source, sourcePort, target, targetPort));
        }

        SelectNodes(created);
        MarkDirty();
        return created;
    }

    private void OnNodeMoved(object? sender, EventArgs e)
    {
        if (sender is NodeViewModel node)
        {
            foreach (var connection in Connections.Where(c => c.Source == node || c.Target == node))
            {
                connection.Update();
            }
        }

        MarkDirty();
    }

    private bool WouldCreateCycle(string sourceNodeId, string targetNodeId)
    {
        // 新边 source -> target 会成环，当且仅当 target 已能到达 source。
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(targetNodeId);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current)) continue;
            if (current == sourceNodeId) return true;

            foreach (var next in Connections.Where(c => c.SourceNodeId == current))
            {
                pending.Push(next.TargetNodeId);
            }
        }

        return false;
    }

    /// <summary>端口类型是否允许连接（含 Any 与点/几何/位姿的互相兼容）。</summary>
    public static bool IsTypeCompatible(string sourceType, string targetType)
    {
        if (string.Equals(sourceType, targetType, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(sourceType, "Any", StringComparison.OrdinalIgnoreCase)
            || string.Equals(targetType, "Any", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 点位/几何/结构化结果可以互相作为几何输入（下游按 Point / Geometry 读取）。
        var source = NormalizeDataType(sourceType);
        var target = NormalizeDataType(targetType);
        return target switch
        {
            "Point" => source is "Point" or "Geometry" or "VisionResult" or "Pose",
            "Geometry" => source is "Point" or "VisionResult" or "Pose",
            "Pose" => source is "Pose" or "Point" or "Geometry" or "VisionResult",
            "Depth" => source is "Depth" or "Image",
            _ => false
        };
    }

    private static string NormalizeDataType(string type)
        => type.Trim() switch
        {
            "PointData" => "Point",
            "GeometryData" => "Geometry",
            "PoseData" => "Pose",
            "VisionResultData" => "VisionResult",
            var other => other
        };
}
