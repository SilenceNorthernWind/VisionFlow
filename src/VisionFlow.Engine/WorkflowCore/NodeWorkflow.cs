using VisionFlow.Core.Models;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace VisionFlow.Engine.WorkflowCore;

public sealed class NodeWorkflowData
{
    public string RunId { get; set; } = string.Empty;

    public string NodeId { get; set; } = string.Empty;
}

/// <summary>
/// 单节点 Workflow Core 工作流。DAG 的层调度由 Core 的 DagRunScheduler 负责，
/// 每个节点的生命周期（Step 执行、错误捕获、宿主线程调度）交给 Workflow Core。
/// </summary>
public sealed class NodeWorkflow : IWorkflow<NodeWorkflowData>
{
    public const string WorkflowId = "VisionFlow.NodeExecution";

    public string Id => WorkflowId;

    public int Version => 1;

    public void Build(IWorkflowBuilder<NodeWorkflowData> builder)
    {
        // 把本次运行的 RunId/NodeId 传入 Step，执行代理据此精确路由到对应节点调用，
        // 避免并行模式下按队列顺序取用时发生错配。
        builder.StartWith<NodeExecutionStep>()
            .Input(step => step.RunId, data => data.RunId)
            .Input(step => step.NodeId, data => data.NodeId);
    }
}

public sealed class NodeExecutionStep : StepBodyAsync
{
    private readonly NodeExecutionBroker _broker;

    public NodeExecutionStep(NodeExecutionBroker broker)
    {
        _broker = broker;
    }

    public string RunId { get; set; } = string.Empty;

    public string NodeId { get; set; } = string.Empty;

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        if (!_broker.TryGet(RunId, NodeId, out var invocation))
        {
            return ExecutionResult.Next();
        }

        try
        {
            var result = await invocation.Body().ConfigureAwait(false);
            invocation.Completion.TrySetResult(result);
        }
        catch (Exception ex)
        {
            invocation.Completion.TrySetResult(NodeResult.Failure(ex.Message, ex.ToString()));
        }

        return ExecutionResult.Next();
    }
}
