using System.Reflection;
using log4net;
using Microsoft.Extensions.DependencyInjection;
using VisionFlow.Core.Models;
using WorkflowCore.Interface;

namespace VisionFlow.Engine.WorkflowCore;

/// <summary>
/// Workflow Core 宿主封装。首次调用时启动内存宿主并注册 NodeWorkflow；
/// 若宿主不可用（例如缺少运行时依赖），自动降级为直接调用，保证生产流程不被基础设施阻断。
/// </summary>
public sealed class WorkflowCoreNodeInvoker : IAsyncDisposable
{
    private readonly NodeExecutionBroker _broker = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly ILog _log = LogManager.GetLogger(
        Assembly.GetEntryAssembly() ?? typeof(WorkflowCoreNodeInvoker).Assembly,
        "VisionFlow.WorkflowCore");

    private IServiceProvider? _serviceProvider;
    private IWorkflowHost? _host;
    private bool _initialized;
    private bool _directMode;

    public bool IsDirectMode => _directMode;

    public async Task<NodeResult> InvokeAsync(
        string runId,
        NodeDefinition node,
        Func<Task<NodeResult>> body,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        if (_directMode || _host is null)
        {
            return await body().ConfigureAwait(false);
        }

        using var registration = _broker.Register(runId, node.Id, body, out var invocation);

        try
        {
            await _host.StartWorkflow<NodeWorkflowData>(
                NodeWorkflow.WorkflowId,
                1,
                new NodeWorkflowData { RunId = runId, NodeId = node.Id }).ConfigureAwait(false);

            return await invocation.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error($"Workflow Core 执行节点失败：{node.Name}", ex);
            return NodeResult.Failure($"Workflow Core 执行失败：{ex.Message}", ex.ToString());
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized) return;

        await _initGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;

            try
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddSingleton(_broker);
                // Workflow Core 通过 IServiceProvider 解析 StepBody；带构造参数的 Step 必须显式注册，
                // 否则宿主无法实例化步骤，工作流会一直停留在 Runnable 而不会执行。
                services.AddTransient<NodeExecutionStep>();
                services.AddWorkflow();

                _serviceProvider = services.BuildServiceProvider();
                _host = _serviceProvider.GetRequiredService<IWorkflowHost>();
                _host.RegisterWorkflow<NodeWorkflow, NodeWorkflowData>();
                _host.Start();

                _log.Info("Workflow Core 宿主已启动，节点将以 Workflow Core Step 方式执行。");
            }
            catch (Exception ex)
            {
                _directMode = true;
                _log.Warn("Workflow Core 宿主启动失败，已切换为直接执行模式。", ex);
            }
            finally
            {
                // 无论成功或降级，只初始化一次，避免每次调用节点都重试启动宿主。
                _initialized = true;
            }
        }
        finally
        {
            _initGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _initGate.Dispose();

        if (_host is not null)
        {
            try
            {
                _host.Stop();
            }
            catch (Exception ex)
            {
                _log.Warn("停止 Workflow Core 宿主失败。", ex);
            }
        }

        if (_serviceProvider is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
