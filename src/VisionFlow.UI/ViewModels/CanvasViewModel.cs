using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using Prism.Commands;
using Prism.Mvvm;
using VisionFlow.Core.Models;
using VisionFlow.UI.Localization;
using VisionFlow.UI.Services;

namespace VisionFlow.UI.ViewModels;

public sealed class CanvasViewModel : BindableBase
{
    private readonly WorkflowDocument _document;
    private readonly WorkflowRuntimeCoordinator _coordinator;
    private readonly ObservableCollection<NodeViewModel> _visibleNodes = new();
    private readonly ObservableCollection<ConnectionViewModel> _visibleConnections = new();
    private readonly System.Windows.Threading.DispatcherTimer _hintTimer;
    private (List<NodeDefinition> Nodes, List<EdgeDefinition> Edges)? _clipboard;
    private double _zoom = 1.0;
    private Geometry? _tempConnectionGeometry;
    private NodeViewModel? _connectionSource;
    private PortViewModel? _connectionAnchor;
    private PortViewModel? _snapTarget;
    private Rect _viewport = Rect.Empty;
    private string _statusHint = Loc.T("canvas.hint");

    /// <summary>画布可视区域变化（滚动/缩放）时触发，由视图重新计算裁剪范围。</summary>
    public event EventHandler? ViewportInvalidated;

    public CanvasViewModel(WorkflowDocument document, WorkflowRuntimeCoordinator coordinator)
    {
        _document = document;
        _coordinator = coordinator;

        DeleteSelectedCommand = new DelegateCommand(DeleteSelected, () => _document.SelectedNodes.Count > 0 || SelectedNode is not null || SelectedConnection is not null);
        DeleteConnectionCommand = new DelegateCommand<ConnectionViewModel?>(DeleteConnection);
        CopySelectedCommand = new DelegateCommand(CopySelection);
        PasteCommand = new DelegateCommand(Paste);
        UndoCommand = new DelegateCommand(Undo, () => _document.CanUndo);
        ZoomInCommand = new DelegateCommand(() => Zoom = Math.Min(2.0, Zoom + 0.1));
        ZoomOutCommand = new DelegateCommand(() => Zoom = Math.Max(0.35, Zoom - 0.1));
        ResetZoomCommand = new DelegateCommand(() => Zoom = 1.0);
        ClearSelectionCommand = new DelegateCommand(() =>
        {
            SelectedConnection = null;
            SelectedNode = null;
        });

        _document.SelectedNodeChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(SelectedNode));
            RaisePropertyChanged(nameof(SelectedNodes));
            DeleteSelectedCommand.RaiseCanExecuteChanged();
        };
        _document.UndoStateChanged += (_, _) => UndoCommand.RaiseCanExecuteChanged();
        _document.SelectedConnectionChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(SelectedConnection));
            DeleteSelectedCommand.RaiseCanExecuteChanged();
        };
        _document.Nodes.CollectionChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(IsEmpty));
            RefreshViewport();
        };
        _document.Connections.CollectionChanged += (_, _) => RefreshViewport();
        _document.SelectedNodeChanged += (_, _) => RefreshViewport();
        _document.Changed += (_, _) => RaisePropertyChanged(nameof(IsDirty));

        _hintTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(4)
        };
        _hintTimer.Tick += (_, _) =>
        {
            _hintTimer.Stop();
            _statusHint = Loc.T("canvas.hint");
            RaisePropertyChanged(nameof(StatusHint));
        };
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            if (!_hintTimer.IsEnabled)
            {
                _statusHint = Loc.T("canvas.hint");
                RaisePropertyChanged(nameof(StatusHint));
            }
        };
    }

    public ObservableCollection<NodeViewModel> Nodes => _document.Nodes;

    public ObservableCollection<ConnectionViewModel> Connections => _document.Connections;

    /// <summary>当前视口内需要渲染的节点（UI 虚拟化后的渲染集合）。</summary>
    public ObservableCollection<NodeViewModel> VisibleNodes => _visibleNodes;

    /// <summary>与可见节点相连的连线集合。</summary>
    public ObservableCollection<ConnectionViewModel> VisibleConnections => _visibleConnections;

    /// <summary>画布顶部提示行；自动调参等操作会临时覆盖，4 秒后恢复操作说明。</summary>
    public string StatusHint
    {
        get => _statusHint;
        private set => SetProperty(ref _statusHint, value);
    }

    public NodeViewModel? SelectedNode
    {
        get => _document.SelectedNode;
        set => _document.SelectedNode = value;
    }

    public IReadOnlyList<NodeViewModel> SelectedNodes => _document.SelectedNodes;

    public ConnectionViewModel? SelectedConnection
    {
        get => _document.SelectedConnection;
        set => _document.SelectedConnection = value;
    }

    public bool IsEmpty => _document.Nodes.Count == 0;

    public bool IsDirty => _document.IsDirty;

    public double Zoom
    {
        get => _zoom;
        set
        {
            if (!SetProperty(ref _zoom, Math.Clamp(value, 0.35, 2.0))) return;
            RaisePropertyChanged(nameof(ZoomText));
            ViewportInvalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    public string ZoomText => $"{Zoom * 100:0}%";

    public Geometry? TempConnectionGeometry
    {
        get => _tempConnectionGeometry;
        private set => SetProperty(ref _tempConnectionGeometry, value);
    }

    public DelegateCommand DeleteSelectedCommand { get; }

    public DelegateCommand<ConnectionViewModel?> DeleteConnectionCommand { get; }

    public DelegateCommand CopySelectedCommand { get; }

    public DelegateCommand PasteCommand { get; }

    public DelegateCommand UndoCommand { get; }

    public DelegateCommand ZoomInCommand { get; }

    public DelegateCommand ZoomOutCommand { get; }

    public DelegateCommand ResetZoomCommand { get; }

    public DelegateCommand ClearSelectionCommand { get; }

    /// <summary>
    /// 汇总节点在上次运行中从各上游端口拿到的数据。脚本编辑器的“运行”按钮用它提供测试输入。
    /// </summary>
    public IReadOnlyDictionary<string, object?> GetCachedInputs(NodeViewModel node)
    {
        var inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (var connection in _document.Connections.Where(c => ReferenceEquals(c.Target, node)))
        {
            if (_coordinator.TryGetCachedOutput(connection.Source.Id, connection.SourcePort.Name, out var value))
            {
                inputs[connection.TargetPort.Name] = value;
            }
        }

        return inputs;
    }

    public NodeViewModel AddNode(NodeTypeDescriptor type, Point position)
    {
        var offset = Nodes.Count * 18 % 140;
        return _document.AddNode(type, Math.Max(20, position.X - NodeViewModel.NodeWidth / 2), Math.Max(20, position.Y - 24));
    }

    public void BeginConnection(PortViewModel port)
    {
        _connectionSource = port.Node;
        _connectionAnchor = port;
        _snapTarget = null;
        TempConnectionGeometry = ConnectionViewModel.BuildGeometry(port.AbsoluteAnchor, port.AbsoluteAnchor);

        // 高亮所有可落点的兼容端口，拖动时用户能直观看到往哪连。
        foreach (var node in _document.Nodes)
        {
            foreach (var port2 in port.IsInput ? node.Outputs : node.Inputs)
            {
                port2.IsConnectCandidate = IsConnectionAllowed(port, port2);
            }
        }
    }

    public void UpdateConnection(Point current)
    {
        if (_connectionAnchor is null) return;

        var target = FindSnapTarget(current);
        if (!ReferenceEquals(target, _snapTarget))
        {
            if (_snapTarget is not null) _snapTarget.IsSnapTarget = false;
            _snapTarget = target;
            if (_snapTarget is not null) _snapTarget.IsSnapTarget = true;
        }

        var endpoint = target?.AbsoluteAnchor ?? current;
        TempConnectionGeometry = ConnectionViewModel.BuildGeometry(_connectionAnchor.AbsoluteAnchor, endpoint);
    }

    public void EndConnection(PortViewModel? target)
    {
        var source = _connectionAnchor;
        var snapped = _snapTarget;
        _connectionAnchor = null;
        _snapTarget = null;
        TempConnectionGeometry = null;
        ClearPortHighlights();

        target ??= snapped;
        if (source is null || target is null)
        {
            return;
        }

        if (source.IsInput && !target.IsInput)
        {
            (source, target) = (target, source);
        }

        if (!source.IsInput && target.IsInput)
        {
            var connection = _document.Connect(source.Node, source, target.Node, target);
            if (connection is not null)
            {
                SelectedNode = target.Node;

                // 连线成功后按上游分辨率与参数取值范围做一次自动调参。
                var changes = AutoParameterAdvisor.Apply(target.Node, source.Node);
                if (changes > 0)
                {
                    FlashHint(Loc.T("canvas.hint.autoadjust", changes, target.Node.Name));
                }
            }
        }
    }

    public void CancelConnection()
    {
        _connectionAnchor = null;
        _snapTarget = null;
        TempConnectionGeometry = null;
        ClearPortHighlights();
    }

    private bool IsConnectionAllowed(PortViewModel anchor, PortViewModel candidate)
    {
        if (anchor.IsInput == candidate.IsInput)
        {
            return false;
        }

        var source = anchor.IsInput ? candidate : anchor;
        var target = anchor.IsInput ? anchor : candidate;

        if (ReferenceEquals(source.Node, target.Node))
        {
            return false;
        }

        if (!WorkflowDocument.IsTypeCompatible(source.Descriptor.DataType, target.Descriptor.DataType))
        {
            return false;
        }

        return !_document.Connections.Any(c =>
            ReferenceEquals(c.Target, target.Node)
            && string.Equals(c.TargetPort.Name, target.Name, StringComparison.OrdinalIgnoreCase));
    }

    private PortViewModel? FindSnapTarget(Point current)
    {
        const double radius = 34;
        const double radiusSquared = radius * radius;

        if (_connectionAnchor is null)
        {
            return null;
        }

        PortViewModel? best = null;
        var bestDistance = radiusSquared;

        foreach (var node in _document.Nodes)
        {
            foreach (var port in _connectionAnchor.IsInput ? node.Outputs : node.Inputs)
            {
                if (!port.IsConnectCandidate) continue;

                var anchor = port.AbsoluteAnchor;
                var dx = anchor.X - current.X;
                var dy = anchor.Y - current.Y;
                var distance = dx * dx + dy * dy;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = port;
                }
            }
        }

        return best;
    }

    private void ClearPortHighlights()
    {
        foreach (var node in _document.Nodes)
        {
            foreach (var port in node.Inputs) port.IsConnectCandidate = false;
            foreach (var port in node.Outputs) port.IsConnectCandidate = false;
            foreach (var port in node.Inputs) port.IsSnapTarget = false;
            foreach (var port in node.Outputs) port.IsSnapTarget = false;
        }
    }

    /// <summary>临时把画布提示替换为一条操作反馈，4 秒后恢复默认说明。</summary>
    public void FlashHint(string message)
    {
        StatusHint = message;
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    /// <summary>更新渲染视口（世界坐标）。留空表示显示全部节点。</summary>
    public void UpdateViewport(Rect worldRect)
    {
        _viewport = worldRect;
        RefreshViewport();
    }

    /// <summary>显示全部节点（滚动区域尚未完成布局时的兜底）。</summary>
    public void ShowAllNodes()
    {
        _viewport = Rect.Empty;
        RefreshViewport();
    }

    private void RefreshViewport()
    {
        if (_viewport.IsEmpty)
        {
            Sync(_visibleNodes, _document.Nodes.ToList());
            Sync(_visibleConnections, _document.Connections.ToList());
            return;
        }

        // 视口外扩一圈，避免滚动时节点在边缘“跳入”。
        var view = _viewport;
        view.Inflate(NodeViewModel.NodeWidth * 1.5, 240);

        var nodes = _document.Nodes
            .Where(n => view.IntersectsWith(new Rect(n.X, n.Y, NodeViewModel.NodeWidth, n.NodeHeight)))
            .ToList();

        // 正在运行或选中的节点始终保留，避免自动滚动时看不到状态。
        foreach (var node in _document.Nodes)
        {
            if ((node.IsRunning || node.IsSelected) && !nodes.Contains(node))
            {
                nodes.Add(node);
            }
        }

        var visibleSet = nodes.ToHashSet();
        var connections = _document.Connections
            .Where(c => visibleSet.Contains(c.Source) || visibleSet.Contains(c.Target))
            .ToList();

        Sync(_visibleNodes, nodes);
        Sync(_visibleConnections, connections);
    }

    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            if (i < target.Count && ReferenceEquals(target[i], item))
            {
                continue;
            }

            var existing = target.IndexOf(item);
            if (existing >= 0)
            {
                target.Move(existing, i);
            }
            else
            {
                target.Insert(i, item);
            }
        }
    }

    public ConnectionViewModel? FindConnection(NodeViewModel source, PortViewModel sourcePort, NodeViewModel target, PortViewModel targetPort)
        => _document.Connections.FirstOrDefault(c =>
            c.Source == source && c.SourcePort == sourcePort && c.Target == target && c.TargetPort == targetPort);

    public void SelectConnection(ConnectionViewModel? connection)
    {
        SelectedConnection = connection;
    }

    /// <summary>画布框选：把矩形范围内的节点设为多选。</summary>
    public void SelectNodes(IEnumerable<NodeViewModel> nodes, NodeViewModel? primary = null)
        => _document.SelectNodes(nodes, primary);

    /// <summary>节点拖动开始时记录一次撤销快照。</summary>
    public void PushUndo() => _document.PushUndo();

    public void CopySelection()
    {
        var (nodes, edges) = _document.CaptureSelection();
        if (nodes.Count == 0) return;
        _clipboard = (nodes, edges);
    }

    public void Paste()
    {
        if (_clipboard is null) return;
        _document.PasteNodes(_clipboard.Value.Nodes, _clipboard.Value.Edges);
    }

    public void Undo() => _document.Undo();

    private void DeleteSelected()
    {
        // 连线优先：同时选中节点和连线时，Delete 先删除连线。
        if (SelectedConnection is not null)
        {
            _document.RemoveConnection(SelectedConnection);
            return;
        }

        var nodes = _document.SelectedNodes.Count > 0
            ? _document.SelectedNodes.ToList()
            : SelectedNode is null ? new List<NodeViewModel>() : new List<NodeViewModel> { SelectedNode };

        if (nodes.Count == 0)
        {
            return;
        }

        // 单次删除只产生一条撤销历史，多选删除也合并为一次。
        _document.PushUndo();

        foreach (var node in nodes)
        {
            _document.RemoveNodeWithoutUndo(node);
        }

        _document.SelectNodes(Array.Empty<NodeViewModel>());
        _document.MarkDirty();
    }

    private void DeleteConnection(ConnectionViewModel? connection)
    {
        if (connection is not null)
        {
            _document.RemoveConnection(connection);
        }
    }
}
