using System.Windows;
using Prism.Events;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Models;
using VisionFlow.Engine;
using VisionFlow.UI.ViewModels;
using Window = System.Windows.Window;

namespace VisionFlow.UI.Views;

/// <summary>
/// 循环节点内置子工作流的编辑器。复用主编辑器的工具箱/画布/属性面板，
/// 但使用独立的 WorkflowDocument，保存时写回循环节点的 SubWorkflow。
/// </summary>
public partial class SubWorkflowEditorWindow : Window
{
    private readonly NodeViewModel _node;
    private readonly WorkflowDocument _document;
    private readonly WorkflowRuntimeCoordinator _coordinator;

    public SubWorkflowEditorWindow(
        NodeViewModel node,
        IAlgorithmRegistry registry,
        WorkflowEngine engine,
        IEventAggregator events)
    {
        InitializeComponent();
        _node = node;

        var isSubflow = IsSubflowMode(node);
        TitleText.Text = isSubflow ? $"{node.Name} · 子流程" : $"{node.Name} · 循环子工作流";
        CountText.Text = isSubflow
            ? "整体执行 1 次"
            : $"循环 {node.Model.GetParameter("Count", "3")} 次";

        _document = new WorkflowDocument(registry);
        _document.Load(BuildInitialDefinition(node, registry));

        var palette = new PaletteViewModel(registry, _document);
        _coordinator = new WorkflowRuntimeCoordinator(engine, _document, events);
        var canvas = new CanvasViewModel(_document, _coordinator);
        var property = new PropertyViewModel(_document);

        PaletteHost.Content = new PaletteView(palette);
        CanvasHost.Content = new CanvasView(canvas);
        PropertyHost.Content = new PropertyView(property);

        _document.Changed += (_, _) =>
            StatusText.Text = $"{_document.Nodes.Count} 个节点 / {_document.Connections.Count} 条连线"
                              + (_document.IsDirty ? " · 未保存" : string.Empty);
    }

    private static WorkflowDefinition BuildInitialDefinition(NodeViewModel node, IAlgorithmRegistry registry)
    {
        if (node.Model.SubWorkflow is { } existing)
        {
            // 使用副本编辑，取消时不会影响原有的循环体。
            return existing.Clone();
        }

        var isSubflow = IsSubflowMode(node);

        var definition = new WorkflowDefinition
        {
            Name = isSubflow ? $"{node.Name} 子流程" : $"{node.Name} 循环体",
            Description = isSubflow
                ? "在子流程输入与子流程输出之间搭建可复用的检测组合。"
                : "在循环输入与循环输出之间搭建每一轮要执行的流程。"
        };

        definition.Nodes.Add(CreateNode(registry, "logic.loopinput", isSubflow ? "子流程输入" : "循环输入", 120, 140));
        definition.Nodes.Add(CreateNode(registry, "logic.loopoutput", isSubflow ? "子流程输出" : "循环输出", 760, 140));
        return definition;
    }

    /// <summary>“循环 / 子流程”节点按 Mode 参数判定；旧版 logic.subflow 保持兼容。</summary>
    private static bool IsSubflowMode(NodeViewModel node)
        => string.Equals(node.TypeKey, "logic.subflow", StringComparison.OrdinalIgnoreCase)
           || string.Equals(node.Model.GetParameter("Mode"), "子流程", StringComparison.Ordinal)
           || (node.Model.Parameters.TryGetValue("Mode", out var mode)
               && string.Equals(mode?.Trim(), "子流程", StringComparison.Ordinal));

    private static NodeDefinition CreateNode(IAlgorithmRegistry registry, string typeKey, string fallbackName, double x, double y)
    {
        var descriptor = registry.Find(typeKey);
        var node = new NodeDefinition
        {
            TypeKey = typeKey,
            Name = descriptor?.DisplayName ?? fallbackName,
            X = x,
            Y = y
        };

        if (descriptor is not null)
        {
            foreach (var parameter in descriptor.Parameters)
            {
                node.Parameters[parameter.Key] = parameter.DefaultValue;
            }
        }

        return node;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        _node.Model.SubWorkflow = _document.BuildDefinition();
        _node.NotifyChanged();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnWindowClosed(object? sender, EventArgs e) => _coordinator.Dispose();
}