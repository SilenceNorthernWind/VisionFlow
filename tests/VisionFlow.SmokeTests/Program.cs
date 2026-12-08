using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using OpenCvSharp;
using VisionFlow.Algorithms.Annotation;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Algorithms.Nodes;
using VisionFlow.Algorithms.Scripting;
using VisionFlow.Algorithms.Services;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Diagnostics;
using VisionFlow.Core.Graphs;
using VisionFlow.Core.Models;
using VisionFlow.Core.Runtime;
using VisionFlow.Core.Scripting;

namespace VisionFlow.SmokeTests;

internal static class Program
{
    private static int _failed;
    private static int _passed;

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("VisionFlow Core 冒烟测试");
        Console.WriteLine("=======================");

        TestTopology();
        TestCycleDetection();
        TestDagLimits();
        await TestParallelismClamp();
        TestSampleWorkflow();
        await TestSerialExecution();
        await TestFailureBlocksDownstream();
        await TestCheckpointResume();
        await TestBreakpointPauseResume();
        await TestDisabledNodeSkipped();
        await TestMultipleSourceNodes();
        TestCheckpointCodec();
        TestIntermediateCache();
        await TestConditionalBranch();
        await TestLoopExecution();
        await TestSubsetRun();
        TestScriptCompiler();
        await TestDataCalculation();
        await TestMultiCondition();
        TestNodeRegistration();
        await TestPythonScriptNode();
        await TestSaveImageAndExcel();
        TestScriptCompletion();
        TestImageSourceSelection();
        await TestRoiSupport();
        TestYoloDescriptor();
        TestNewVisionNodesRegistered();
        await TestUnifiedLoopSubWorkflow();
        TestPoseCorrectionAndRoi();
        await TestGeometryNodes();
        await TestCaliperNode();
        await TestContourTemplateNode();
        await TestCalibrationNode();
        await TestGeometryMeasureNode();
        await TestDefectInspectionNode();
        await TestOcrExternalCommand();
        TestRoundFiveNodeRegistration();
        await TestOrchestrationNodes();
        await TestImageProcessingNodes();
        TestRoundSixRegistration();
        TestTypedResultPorts();
        await TestMultiShapeRoi();
        await TestTransformAndReport();
        TestCodeHighlighting();
        TestPointAndStructuredResults();
        await TestContourFeatureLearning();
        TestMultiPointCalibration();
        TestResourceMonitoring();
        await TestRoundNineOutputsAndCategories();
        await TestRoundTenDataAndRoi();
        await TestRoundElevenTemplatesAndConversion();
        await TestRoundTwelveAggregateCalibrationAndMerge();
        await TestRoundThirteenPoseType();
        await TestRoundFourteenDepth3D();
        await TestRoundFourteenTechStack();
        await TestRoundFifteenOnnxOcrAndScriptPaths();
        await TestRoundTwentyPerformanceAndMemory();
        TestRoundTwentyOneAnnotationPipeline();

        Console.WriteLine("=======================");
        Console.WriteLine($"通过 {_passed}，失败 {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static void TestTopology()
    {
        Console.WriteLine("\n[1] DAG 校验与拓扑分层");
        var (workflow, a, b, c, d) = BuildDiamond();
        var analysis = DagAnalyzer.Analyze(workflow);

        Check("工作流校验通过", analysis.IsValid, string.Join("; ", analysis.Errors));
        Check("拓扑层数为 3", analysis.Levels.Count == 3, $"实际 {analysis.Levels.Count}");
        Check("层 0 包含 A 与 D", analysis.Levels[0].Select(n => n.Name).OrderBy(n => n).SequenceEqual(new[] { "A", "D" }),
            string.Join(",", analysis.Levels[0].Select(n => n.Name)));
        Check("层 1 包含 B", analysis.Levels[1].Select(n => n.Name).SequenceEqual(new[] { "B" }));
        Check("层 2 包含 C", analysis.Levels[2].Select(n => n.Name).SequenceEqual(new[] { "C" }));
        Check("拓扑顺序满足依赖 A<B<C",
            IndexOf(analysis, a) < IndexOf(analysis, b) && IndexOf(analysis, b) < IndexOf(analysis, c));
        Check("独立节点 D 存在", analysis.Order.Contains(d));
    }

    private static void TestDagLimits()
    {
        Console.WriteLine("\n[2b] 工作流规模上限");

        var tooManyNodes = new WorkflowDefinition { Name = "too-many-nodes" };
        for (var i = 0; i <= DagAnalyzer.MaxNodeCount; i++)
        {
            tooManyNodes.Nodes.Add(new NodeDefinition { Id = "n" + i, Name = "N" + i, TypeKey = "test" });
        }

        var nodeAnalysis = DagAnalyzer.Analyze(tooManyNodes);
        Check("节点超限被拒绝",
            !nodeAnalysis.IsValid && nodeAnalysis.Errors.Any(e => e.Contains("节点数")),
            string.Join("; ", nodeAnalysis.Errors));

        var tooManyEdges = new WorkflowDefinition { Name = "too-many-edges" };
        AddNode(tooManyEdges, "E0");
        AddNode(tooManyEdges, "E1");
        for (var i = 0; i <= DagAnalyzer.MaxEdgeCount; i++)
        {
            tooManyEdges.Edges.Add(new EdgeDefinition
            {
                SourceNodeId = "E0",
                SourcePort = "Out",
                TargetNodeId = "E1",
                TargetPort = "In" + i
            });
        }

        var edgeAnalysis = DagAnalyzer.Analyze(tooManyEdges);
        Check("连线超限被拒绝",
            !edgeAnalysis.IsValid && edgeAnalysis.Errors.Any(e => e.Contains("连线数")),
            string.Join("; ", edgeAnalysis.Errors));
    }

    private static async Task TestParallelismClamp()
    {
        Console.WriteLine("\n[2c] 层内并行度上限");

        var workflow = new WorkflowDefinition { Name = "parallel-clamp" };
        for (var i = 0; i < 80; i++)
        {
            AddNode(workflow, "P" + i);
        }

        var running = 0;
        var peak = 0;
        var gate = new object();

        var summary = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions
            {
                RunId = "parallel-clamp",
                ExecuteIndependentNodesInParallel = true,
                MaxDegreeOfParallelism = 1000,
                PersistCheckpoint = false
            },
            async (node, inputs, progress, token) =>
            {
                lock (gate)
                {
                    running++;
                    peak = Math.Max(peak, running);
                }

                await Task.Delay(10, token);

                lock (gate)
                {
                    running--;
                }

                return NodeResult.Ok(
                    new Dictionary<string, object?> { ["Value"] = node.Id },
                    null);
            },
            new RecordingObserver(),
            new PauseController());

        Check("并行度被钳制在上限以内",
            peak is > 1 and <= DagRunScheduler.MaxParallelism,
            $"峰值 {peak}，上限 {DagRunScheduler.MaxParallelism}");
        Check("并行运行全部完成",
            summary.Status == RunStatus.Completed && summary.SucceededCount == 80,
            $"{summary.Status} / {summary.SucceededCount}");
    }

    private static void TestCycleDetection()
    {
        Console.WriteLine("\n[2] 环检测");
        var workflow = new WorkflowDefinition { Name = "cycle" };
        var a = AddNode(workflow, "A");
        var b = AddNode(workflow, "B");
        AddEdge(workflow, a, b);
        AddEdge(workflow, b, a);

        var analysis = DagAnalyzer.Analyze(workflow);
        Check("检测到环并判定无效", !analysis.IsValid);
        Check("错误信息包含环提示", analysis.Errors.Any(e => e.Contains("环")), string.Join("; ", analysis.Errors));
    }

    private static void TestSampleWorkflow()
    {
        Console.WriteLine("\n[3] 内置示例流程");
        var workflow = SampleWorkflows.CreateInspectionDemo();
        var analysis = DagAnalyzer.Analyze(workflow);

        Check("示例工作流校验通过", analysis.IsValid, string.Join("; ", analysis.Errors));
        Check("示例包含 8 个节点", workflow.Nodes.Count == 8, $"实际 {workflow.Nodes.Count}");
        Check("示例包含 8 条连线", workflow.Edges.Count == 8, $"实际 {workflow.Edges.Count}");
        Check("示例可深拷贝", workflow.Clone().Nodes.Count == workflow.Nodes.Count);
    }

    private static async Task TestSerialExecution()
    {
        Console.WriteLine("\n[4] 串行调度与依赖顺序");
        var (workflow, a, b, c, d) = BuildDiamond();
        var order = new List<string>();
        var observer = new RecordingObserver();
        var scheduler = new DagRunScheduler();
        var analysis = DagAnalyzer.Analyze(workflow);

        var summary = await scheduler.RunAsync(
            workflow,
            new RunOptions { RunId = "run-serial", ExecuteIndependentNodesInParallel = false },
            (node, inputs, progress, token) =>
            {
                lock (order) order.Add(node.Name);
                progress.Report(0.5);
                progress.Report(1);
                return Task.FromResult(NodeResult.Ok(
                    new Dictionary<string, object?> { ["Image"] = new FakeImage(node.Name) },
                    preview: new FakeImage(node.Name),
                    metrics: new Dictionary<string, double> { ["score"] = 1 }));
            },
            observer,
            new PauseController(),
            new MemoryCheckpointStore(),
            new MemoryArtifactStore());

        Check("运行状态为 Completed", summary.Status == RunStatus.Completed, summary.Error);
        Check("所有节点成功", summary.SucceededCount == 4, summary.SucceededCount.ToString());
        Check("执行顺序与拓扑顺序一致",
            order.SequenceEqual(analysis.Order.Select(n => n.Name)),
            string.Join(",", order));
        Check("依赖顺序 A<B<C", order.IndexOf("A") < order.IndexOf("B") && order.IndexOf("B") < order.IndexOf("C"));
        Check("每个节点都有输出摘要", summary.Nodes.All(n => n.Status == NodeRunStatus.Succeeded));
        Check("节点进度在 0..1 范围内", observer.ProgressValues.All(v => v is >= 0 and <= 1));
        Check("最终预览存在", summary.FinalPreview is FakeImage);
        Check("总进度最终为 1", Math.Abs(observer.LastRunProgress - 1) < 0.0001, observer.LastRunProgress.ToString("0.###"));
    }

    private static async Task TestFailureBlocksDownstream()
    {
        Console.WriteLine("\n[5] 节点失败阻断下游");
        var (workflow, a, b, c, d) = BuildDiamond();
        var observer = new RecordingObserver();
        var scheduler = new DagRunScheduler();

        var summary = await scheduler.RunAsync(
            workflow,
            new RunOptions { RunId = "run-fail", FailFast = true, ExecuteIndependentNodesInParallel = false },
            (node, inputs, progress, token) => Task.FromResult(
                node == b
                    ? NodeResult.Failure("阈值参数非法")
                    : NodeResult.Ok(new Dictionary<string, object?> { ["Image"] = new FakeImage(node.Name) })),
            observer,
            new PauseController());

        Check("运行状态为 Failed", summary.Status == RunStatus.Failed, summary.Status.ToString());
        Check("失败节点数为 1", summary.FailedCount == 1, summary.FailedCount.ToString());
        Check("下游 C 被跳过", summary.Nodes.Single(n => n.NodeId == c.Id).Status == NodeRunStatus.Skipped);
        Check("独立节点 D 仍执行", summary.Nodes.Single(n => n.NodeId == d.Id).Status == NodeRunStatus.Succeeded);
        Check("错误信息记录节点名", summary.Error?.Contains("B") == true, summary.Error);
        Check("运行未标记成功", summary.Status != RunStatus.Completed);
    }

    private static async Task TestCheckpointResume()
    {
        Console.WriteLine("\n[6] 检查点保存与断点续跑");
        var (workflow, a, b, c, d) = BuildDiamond();
        var checkpoints = new MemoryCheckpointStore();
        var artifacts = new MemoryArtifactStore();

        var firstRun = new List<string>();
        var first = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions { RunId = "run-resume", FailFast = true, PersistCheckpoint = true },
            (node, inputs, progress, token) =>
            {
                lock (firstRun) firstRun.Add(node.Name);
                if (node == b)
                {
                    return Task.FromResult(NodeResult.Failure("模拟运行中断"));
                }

                return Task.FromResult(NodeResult.Ok(new Dictionary<string, object?>
                {
                    ["Image"] = new FakeImage(node.Name)
                }, new FakeImage(node.Name)));
            },
            new RecordingObserver(),
            new PauseController(),
            checkpoints,
            artifacts);

        Check("首次运行失败", first.Status == RunStatus.Failed, first.Status.ToString());

        var saved = await checkpoints.LoadAsync("run-resume");
        Check("检查点已写入", saved is not null);
        Check("检查点记录已完成节点", saved!.CompletedNodeIds.Count >= 2, saved.CompletedNodeIds.Count.ToString());
        Check("检查点保存了图像工件", saved.Outputs.Values.SelectMany(p => p.Values)
            .Any(v => v.Kind == PersistedValueKinds.Artifact), "未找到 artifact 记录");

        var started = new List<string>();
        var second = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions
            {
                RunId = "run-resume",
                FailFast = true,
                ResumeFrom = saved,
                PersistCheckpoint = true
            },
            (node, inputs, progress, token) =>
            {
                lock (started) started.Add(node.Name);
                return Task.FromResult(NodeResult.Ok(new Dictionary<string, object?> { ["Image"] = new FakeImage(node.Name) }));
            },
            new RecordingObserver(),
            new PauseController(),
            checkpoints,
            artifacts);

        Check("续跑最终成功", second.Status == RunStatus.Completed, second.Error);
        Check("续跑跳过已完成节点", !started.Contains("A") && !started.Contains("D"), string.Join(",", started));
        Check("续跑执行未完成节点", started.Contains("B") && started.Contains("C"), string.Join(",", started));
        Check("续跑后所有节点成功", second.SucceededCount == 4, second.SucceededCount.ToString());

        var completed = await checkpoints.LoadAsync("run-resume");
        Check("续跑后检查点状态为 Completed", completed?.Status == RunStatus.Completed, completed?.Status.ToString());
    }

    private static async Task TestBreakpointPauseResume()
    {
        Console.WriteLine("\n[7] 断点暂停与继续");
        var workflow = new WorkflowDefinition { Name = "breakpoint" };
        var a = AddNode(workflow, "A");
        var b = AddNode(workflow, "B");
        b.IsBreakpoint = true;
        AddEdge(workflow, a, b);

        var pause = new PauseController();
        var observer = new RecordingObserver();
        var scheduler = new DagRunScheduler();

        var runTask = scheduler.RunAsync(
            workflow,
            new RunOptions { RunId = "run-breakpoint", HonorBreakpoints = true },
            (node, inputs, progress, token) => Task.FromResult(NodeResult.Ok()),
            observer,
            pause);

        var reachedBreakpoint = false;
        for (var i = 0; i < 100; i++)
        {
            if (pause.IsPaused && !runTask.IsCompleted)
            {
                reachedBreakpoint = true;
                break;
            }

            await Task.Delay(20);
        }

        Check("命中断点后运行暂停", reachedBreakpoint, $"isPaused={pause.IsPaused}, completed={runTask.IsCompleted}");
        Check("暂停状态已上报 UI", observer.States.Any(s => s.Status == NodeRunStatus.Paused));

        pause.Resume();
        var summary = await runTask.WaitAsync(TimeSpan.FromSeconds(10));

        Check("继续后运行完成", summary.Status == RunStatus.Completed, summary.Error);
        Check("断点节点最终成功", observer.States.Any(s => s.NodeId == b.Id && s.Status == NodeRunStatus.Succeeded));
    }

    private static async Task TestDisabledNodeSkipped()
    {
        Console.WriteLine("\n[8] 禁用节点跳过");
        var workflow = new WorkflowDefinition { Name = "disabled" };
        var a = AddNode(workflow, "A");
        var b = AddNode(workflow, "B");
        b.IsEnabled = false;
        AddEdge(workflow, a, b);

        var summary = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions { RunId = "run-disabled" },
            (node, inputs, progress, token) => Task.FromResult(NodeResult.Ok()),
            new RecordingObserver(),
            new PauseController());

        Check("禁用节点被跳过", summary.Nodes.Single(n => n.NodeId == b.Id).Status == NodeRunStatus.Skipped);
        Check("运行仍可完成", summary.Status == RunStatus.Completed, summary.Error);
    }

    private static void TestCheckpointCodec()
    {
        Console.WriteLine("\n[10] 检查点值编码");
        var scalars = new object?[] { "text", 42L, 3.14d, true, new List<object?> { 1L, "two" } };

        var roundTrips = scalars.Select(value =>
        {
            var encoded = CheckpointValueCodec.Encode(value);
            var decoded = encoded is null ? null : CheckpointValueCodec.Decode(encoded);
            return (value, decoded);
        }).ToList();

        Check("字符串往返", Equals(roundTrips[0].decoded, "text"));
        Check("整数往返", Equals(roundTrips[1].decoded, 42L), roundTrips[1].decoded?.ToString());
        Check("小数往返", roundTrips[2].decoded is double d && Math.Abs(d - 3.14) < 0.0001);
        Check("布尔往返", Equals(roundTrips[3].decoded, true));
        Check("数组往返", roundTrips[4].decoded is IEnumerable<object?> list && list.Count() == 2);
    }

    private static void TestIntermediateCache()
    {
        Console.WriteLine("\n[11] 中间运行图缓存");

        var cache = new InMemoryIntermediateResultCache();
        cache.Set("run-1", "node-a", new Dictionary<string, object?> { ["Image"] = "a.png" });

        Check("按运行与节点取回输出", cache.TryGet("run-1", "node-a", out var bag) && Equals(bag["Image"], "a.png"));
        Check("不同运行互不影响", !cache.TryGet("run-2", "node-a", out _));

        cache.Set("run-2", "node-a", new Dictionary<string, object?> { ["Image"] = "b.png" });
        cache.RemoveRun("run-1");

        Check("清理运行后不可再取回", !cache.TryGet("run-1", "node-a", out _));
        Check("其他运行缓存保留", cache.TryGet("run-2", "node-a", out var kept) && Equals(kept["Image"], "b.png"));
    }

    private static async Task TestMultipleSourceNodes()
    {
        Console.WriteLine("\n[9] 多图像源调度");
        var workflow = new WorkflowDefinition { Name = "multi-source" };
        var local = AddNode(workflow, "本地图像");
        local.TypeKey = "image.source";
        local.Parameters["SourceType"] = "File";
        var sample = AddNode(workflow, "示例图像");
        sample.TypeKey = "image.source";
        sample.Parameters["SourceType"] = "Synthetic";
        var gray = AddNode(workflow, "灰度化");

        // 只给示例图像接下游，本地图像保持无连线：验证未接线的图像源同样会被调度。
        AddEdge(workflow, sample, gray);

        var executed = new List<string>();
        var summary = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions { RunId = "run-multi-source", FailFast = true, ExecuteIndependentNodesInParallel = false },
            (node, inputs, progress, token) =>
            {
                lock (executed) executed.Add(node.Name);
                return Task.FromResult(NodeResult.Ok(
                    new Dictionary<string, object?> { ["Image"] = new FakeImage(node.Name) },
                    new FakeImage(node.Name)));
            },
            new RecordingObserver(),
            new PauseController());

        Check("两个根图像源都执行", executed.Contains("本地图像") && executed.Contains("示例图像"),
            string.Join(",", executed));
        Check("未连线的图像源也执行", summary.Nodes.Single(n => n.NodeId == local.Id).Status == NodeRunStatus.Succeeded);
        Check("多图像源流程全部成功", summary.Status == RunStatus.Completed && summary.SucceededCount == 3,
            $"{summary.Status} / {summary.SucceededCount}");
        Check("图像源位于同一拓扑层", DagAnalyzer.Analyze(workflow).Levels[0].Count == 2);
    }

    private static async Task TestConditionalBranch()
    {
        Console.WriteLine("\n[12] 条件分支只执行命中的下游");
        var workflow = new WorkflowDefinition { Name = "condition" };
        var condition = AddNode(workflow, "条件", "logic.condition");
        var trueNode = AddNode(workflow, "成立分支");
        var falseNode = AddNode(workflow, "不成立分支");
        AddEdge(workflow, condition, trueNode, "True");
        AddEdge(workflow, condition, falseNode, "False");

        var executed = new List<string>();
        var summary = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions { RunId = "run-condition", ExecuteIndependentNodesInParallel = false },
            (node, inputs, progress, token) =>
            {
                lock (executed) executed.Add(node.Name);
                var result = NodeResult.Ok(
                    new Dictionary<string, object?> { ["Image"] = new FakeImage(node.Name) },
                    new FakeImage(node.Name));

                if (node.Id == condition.Id)
                {
                    result.MarkInactive("False");
                }

                return Task.FromResult(result);
            },
            new RecordingObserver(),
            new PauseController());

        Check("条件分支运行完成", summary.Status == RunStatus.Completed, summary.Error);
        Check("命中分支执行", executed.Contains("成立分支"), string.Join(",", executed));
        Check("未命中分支被跳过",
            summary.Nodes.Single(n => n.NodeId == falseNode.Id).Status == NodeRunStatus.Skipped);
        Check("跳过原因为条件未命中",
            summary.Nodes.Single(n => n.NodeId == falseNode.Id).Error == "条件分支未命中",
            summary.Nodes.Single(n => n.NodeId == falseNode.Id).Error);
    }

    private static async Task TestLoopExecution()
    {
        Console.WriteLine("\n[13] 计数循环执行");
        var workflow = new WorkflowDefinition { Name = "loop" };
        var start = AddNode(workflow, "循环开始", "logic.loop");
        var body = AddNode(workflow, "循环体");
        var end = AddNode(workflow, "循环结束", "logic.loopend");
        start.Parameters["Count"] = "3";
        AddEdge(workflow, start, body);
        AddEdge(workflow, body, end);

        var counts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var summary = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions { RunId = "run-loop", ExecuteIndependentNodesInParallel = false },
            (node, inputs, progress, token) =>
            {
                counts.AddOrUpdate(node.Name, 1, (_, current) => current + 1);
                return Task.FromResult(NodeResult.Ok(
                    new Dictionary<string, object?>
                    {
                        ["Image"] = new FakeImage(node.Name),
                        ["Index"] = (double)(counts.TryGetValue(node.Name, out var index) ? index - 1 : 0)
                    },
                    new FakeImage(node.Name)));
            },
            new RecordingObserver(),
            new PauseController());

        Check("循环运行完成", summary.Status == RunStatus.Completed, summary.Error);
        Check("循环起点只执行一次", counts.GetValueOrDefault("循环开始") == 1,
            counts.GetValueOrDefault("循环开始").ToString());
        Check("循环体执行 3 次", counts.GetValueOrDefault("循环体") == 3,
            counts.GetValueOrDefault("循环体").ToString());
        Check("循环结束执行 3 次", counts.GetValueOrDefault("循环结束") == 3,
            counts.GetValueOrDefault("循环结束").ToString());
        Check("循环后全部节点成功", summary.SucceededCount == 3, summary.SucceededCount.ToString());
    }

    private static async Task TestSubsetRun()
    {
        Console.WriteLine("\n[14] 单节点 / 子图运行");
        var (workflow, a, b, c, d) = BuildDiamond();
        var onlyB = new List<string>();
        var scheduler = new DagRunScheduler();

        var summary = await scheduler.RunAsync(
            workflow,
            new RunOptions
            {
                RunId = "run-subset-b",
                ExecuteIndependentNodesInParallel = false,
                TargetNodeIds = new List<string> { b.Id },
                IncludeUpstreamNodes = false,
                SeedOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal)
                {
                    [a.Id] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Image"] = new FakeImage("A")
                    }
                }
            },
            (node, inputs, progress, token) =>
            {
                onlyB.Add(node.Name);
                Check("单节点运行读取到上游缓存", inputs.TryGetValue("Image", out var image) && image is FakeImage);
                return Task.FromResult(NodeResult.Ok(
                    new Dictionary<string, object?> { ["Image"] = new FakeImage(node.Name) },
                    new FakeImage(node.Name)));
            },
            new RecordingObserver(),
            new PauseController());

        Check("仅执行目标节点", onlyB.SequenceEqual(new[] { "B" }), string.Join(",", onlyB));
        Check("子集运行汇总只包含目标节点", summary.Nodes.Count == 1 && summary.Nodes[0].NodeId == b.Id);
        Check("子集运行状态为 Completed", summary.Status == RunStatus.Completed, summary.Error);

        var withUpstream = new List<string>();
        var summary2 = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions
            {
                RunId = "run-subset-upstream",
                ExecuteIndependentNodesInParallel = false,
                TargetNodeIds = new List<string> { b.Id },
                IncludeUpstreamNodes = true
            },
            (node, inputs, progress, token) =>
            {
                withUpstream.Add(node.Name);
                return Task.FromResult(NodeResult.Ok(
                    new Dictionary<string, object?> { ["Image"] = new FakeImage(node.Name) },
                    new FakeImage(node.Name)));
            },
            new RecordingObserver(),
            new PauseController());

        Check("运行到节点包含上游", withUpstream.SequenceEqual(new[] { "A", "B" }), string.Join(",", withUpstream));
        Check("运行到节点不执行无关分支", !withUpstream.Contains("C") && !withUpstream.Contains("D"));
        Check("运行到节点成功", summary2.Status == RunStatus.Completed && summary2.SucceededCount == 2,
            $"{summary2.Status} / {summary2.SucceededCount}");
    }

    private static void TestScriptCompiler()
    {
        Console.WriteLine("\n[15] C# 脚本编译与执行");
        var compiled = ScriptCompiler.Compile(ScriptCompiler.DefaultScript, string.Empty);
        Check("默认脚本模板编译通过", compiled.Success, compiled.Error);
        Check("编译结果包含执行入口", compiled.Runner is not null);

        if (compiled.Runner is not null)
        {
            var context = new ScriptContext();
            var returned = compiled.Runner(context);
            Check("默认脚本返回上游值", returned is null);
            Check("脚本可写入下游输出",
                context.Outputs.TryGetValue("Text", out var text) && (text as string) == "脚本执行完成",
                text?.ToString());
        }

        var invalid = ScriptCompiler.Compile("var x = ;", string.Empty);
        Check("语法错误被诊断", !invalid.Success && invalid.Diagnostics.Any(d => d.IsError), invalid.Error);

        // 文件头 using 必须提升到类声明之前，否则会被当成方法内 using 语句（CS0118/CS1001）。
        const string usingScript = """
using System.Text;
var builder = new StringBuilder();
ctx.SetOutput("Text", builder.Append("ok").ToString());
return 42;
""";
        var withUsing = ScriptCompiler.Compile(usingScript, string.Empty);
        Check("脚本头部 using 提升后编译通过", withUsing.Success, withUsing.Error);
        if (withUsing.Runner is not null)
        {
            var usingContext = new ScriptContext();
            var usingValue = withUsing.Runner(usingContext);
            Check("提升 using 的脚本可执行",
                Equals(usingValue, 42) && usingContext.Outputs.TryGetValue("Text", out var usingText)
                    && (usingText as string) == "ok",
                usingValue?.ToString());
        }

        var referenceDirectory = ScriptCompiler.EnsureReferenceDirectory();
        Check("默认 DLL 目录可用", Directory.Exists(referenceDirectory), referenceDirectory);
        Check("引用目录留空回退默认目录",
            ScriptCompiler.ResolveReferenceDirectory("   ") == ScriptCompiler.DefaultReferenceDirectory);
        Check("引用目录去除首尾引号",
            ScriptCompiler.ResolveReferenceDirectory("\"D:\\Libs\"") == "D:\\Libs");
    }

    private static async Task TestDataCalculation()
    {
        Console.WriteLine("\n[16] 数据处理与基础计算");
        var calculator = new DataCalculateNode();

        var multiply = await calculator.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calc-multiply",
            Node = new NodeDefinition { Name = "乘法", TypeKey = "data.calculate" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = 6.5,
                ["B"] = 2.0
            },
            Parameters = Parameters(("Operation", "乘 A×B"))
        });

        Check("乘法计算结果正确",
            multiply.Success && multiply.Outputs["Value"] is double product && Math.Abs(product - 13) < 1e-9,
            multiply.Outputs.TryGetValue("Value", out var productValue) ? productValue?.ToString() : multiply.Error);
        Check("计算结果同时输出文本",
            multiply.Outputs["Text"] is string productText && productText == "13", multiply.Outputs["Text"]?.ToString());

        var absolute = await calculator.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calc-abs",
            Node = new NodeDefinition { Name = "绝对值", TypeKey = "data.calculate" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = -4.5 },
            Parameters = Parameters(("Operation", "绝对值 |A|"))
        });

        Check("绝对值计算正确",
            absolute.Success && absolute.Outputs["Value"] is double abs && Math.Abs(abs - 4.5) < 1e-9,
            absolute.Outputs["Value"]?.ToString());

        var constants = await calculator.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calc-constant",
            Node = new NodeDefinition { Name = "常量计算", TypeKey = "data.calculate" },
            Parameters = Parameters(("Operation", "绝对值 |A|"), ("OperandA", "-8"))
        });

        Check("未接线时使用常量参数",
            constants.Success && constants.Outputs["Value"] is double constant && Math.Abs(constant - 8) < 1e-9,
            constants.Outputs["Value"]?.ToString());

        var divideByZero = await calculator.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calc-zero",
            Node = new NodeDefinition { Name = "除零", TypeKey = "data.calculate" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = 1.0, ["B"] = 0.0 },
            Parameters = Parameters(("Operation", "除 A÷B"))
        });

        Check("除零返回明确失败", !divideByZero.Success && divideByZero.Error?.Contains("除数") == true, divideByZero.Error);

        var average = await calculator.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calc-average",
            Node = new NodeDefinition { Name = "平均值", TypeKey = "data.calculate" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = 1.0,
                ["B"] = 2.0,
                ["C"] = 3.0,
                ["D"] = 4.0
            },
            Parameters = Parameters(
                ("Expression", "(A+B+C+D)/4"),
                ("ConstantA", "0"), ("ConstantB", "0"), ("ConstantC", "0"),
                ("ConstantD", "0"), ("ConstantE", "0"), ("ConstantF", "0"))
        });

        Check("公式 (A+B+C+D)/4 取得平均值",
            average.Success && average.Outputs["Value"] is double averageValue && Math.Abs(averageValue - 2.5) < 1e-9,
            average.Success ? average.Outputs["Value"]?.ToString() : average.Error);

        var absoluteSum = await calculator.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calc-abs-sum",
            Node = new NodeDefinition { Name = "绝对值和", TypeKey = "data.calculate" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["F"] = -3.0,
                ["E"] = 7.0
            },
            Parameters = Parameters(("Expression", "Math.Abs(F+E)"))
        });

        Check("公式支持 Math.Abs 与变量组合",
            absoluteSum.Success && absoluteSum.Outputs["Value"] is double absSum && Math.Abs(absSum - 4) < 1e-9,
            absoluteSum.Success ? absoluteSum.Outputs["Value"]?.ToString() : absoluteSum.Error);

        var logarithm = await calculator.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calc-log",
            Node = new NodeDefinition { Name = "对数", TypeKey = "data.calculate" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = 100.0 },
            Parameters = Parameters(("Expression", "Math.Log(A)/Math.Log(10)"))
        });

        Check("公式支持 Math.Log 对数计算",
            logarithm.Success && logarithm.Outputs["Value"] is double logValue && Math.Abs(logValue - 2) < 1e-9,
            logarithm.Success ? logarithm.Outputs["Value"]?.ToString() : logarithm.Error);

        var sixConstants = await calculator.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calc-six-constants",
            Node = new NodeDefinition { Name = "六常量", TypeKey = "data.calculate" },
            Parameters = Parameters(
                ("Expression", "(A+B+C+D+E+F)/6"),
                ("ConstantA", "1"), ("ConstantB", "2"), ("ConstantC", "3"),
                ("ConstantD", "4"), ("ConstantE", "5"), ("ConstantF", "6"))
        });

        Check("六个常量输入可同时参与公式",
            sixConstants.Success && sixConstants.Outputs["Value"] is double sixAverage && Math.Abs(sixAverage - 3.5) < 1e-9,
            sixConstants.Success ? sixConstants.Outputs["Value"]?.ToString() : sixConstants.Error);

        Check("数据计算提供 A~F 六个输入端口",
            calculator.Descriptor.Inputs.Select(p => p.Name).SequenceEqual(new[] { "A", "B", "C", "D", "E", "F" }),
            string.Join(",", calculator.Descriptor.Inputs.Select(p => p.Name)));
    }

    private static async Task TestMultiCondition()
    {
        Console.WriteLine("\n[17] 多条件判断");
        var node = new MultiConditionNode();
        using var image = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(100));

        var andResult = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "multi-and",
            Node = new NodeDefinition { Name = "多条件", TypeKey = "logic.multiCondition" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = 5.0,
                ["B"] = "OK",
                ["Image"] = image
            },
            Parameters = Parameters(
                ("Conditions", "A 大于 3\nB 包含 ok"),
                ("Logic", "全部满足 (AND)"),
                ("IgnoreCase", "true"))
        });

        Check("AND 条件全部成立", andResult.Outputs["Result"]?.ToString() == "true", andResult.Outputs["Message"]?.ToString());
        Check("命中后输出 True 分支图像",
            andResult.Outputs.TryGetValue("True", out var trueBranch) && trueBranch is IImagePayload);
        Check("未命中的 False 分支被标记未激活", andResult.InactivePorts.Contains("False"));
        Check("逐条条件结果被记录",
            andResult.Outputs["Details"] is string details && details.Contains("√") && details.Contains("√"));

        var orResult = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "multi-or",
            Node = new NodeDefinition { Name = "多条件", TypeKey = "logic.multiCondition" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = 1.0,
                ["B"] = "OK"
            },
            Parameters = Parameters(
                ("Conditions", "A 大于 3\nB 包含 ok"),
                ("Logic", "任一满足 (OR)"),
                ("IgnoreCase", "true"))
        });

        Check("OR 条件任一成立即命中", orResult.Outputs["Result"]?.ToString() == "true", orResult.Outputs["Message"]?.ToString());

        var missResult = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "multi-miss",
            Node = new NodeDefinition { Name = "多条件", TypeKey = "logic.multiCondition" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = 1.0,
                ["B"] = "NO"
            },
            Parameters = Parameters(("Conditions", "A 大于 3\nB 包含 ok"), ("Logic", "全部满足 (AND)"))
        });

        Check("条件未命中返回 false", missResult.Outputs["Result"]?.ToString() == "false", missResult.Outputs["Message"]?.ToString());
        Check("未命中时 True 分支未激活", missResult.InactivePorts.Contains("True"));
    }

    private static void TestNodeRegistration()
    {
        Console.WriteLine("\n[18] 新增节点注册与模型导入");
        var registry = new AlgorithmRegistry();
        registry.ScanAssembly(typeof(ImageSourceNode).Assembly);

        foreach (var (key, name) in new[]
                 {
                     ("data.calculate", "数据计算"),
                     ("logic.multiCondition", "多条件判断"),
                     ("ai.onnx", "ONNX 推理"),
                     ("ai.yolo", "YOLO 检测"),
                     ("script.python", "Python 脚本"),
                     ("io.saveImage", "保存图像"),
                     ("io.saveExcel", "保存 Excel")
                 })
        {
            Check($"注册表包含{name}节点", registry.Find(key) is not null, key);
        }

        Check("注册表按类型键创建节点实例", registry.Create("logic.multiCondition") is MultiConditionNode);
        Check("YOLO 节点暴露模型文件参数",
            registry.Find("ai.yolo")?.Parameters.Any(p => p.Key == "ModelPath") == true);
        Check("存图节点暴露格式与质量参数",
            registry.Find("io.saveImage")?.Parameters.Any(p => p.Key == "Format") == true
            && registry.Find("io.saveImage")?.Parameters.Any(p => p.Key == "Quality") == true);

        var onnx = new OnnxInferenceNode();
        Check("ONNX 节点类型键正确", onnx.Descriptor.TypeKey == "ai.onnx");
        Check("YOLO 节点类型键正确", new YoloDetectNode().Descriptor.TypeKey == "ai.yolo");
    }

    private static async Task TestPythonScriptNode()
    {
        Console.WriteLine("\n[19] Python 脚本节点");
        var node = new PythonScriptNode();
        const string script = """
value = ctx.get_input("Value") or 0
ctx.set_output("Value", float(value) * 3)
ctx.set_output("Text", "py:%s" % value)
ctx.set_output("Result", "done")
ctx.log("hello-python")
""";

        var result = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "python-run",
            Node = new NodeDefinition { Name = "Python", TypeKey = "script.python" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Value"] = 4.0
            },
            Parameters = Parameters(
                ("PythonPath", "python"),
                ("Script", script),
                ("TimeoutMs", "30000"))
        });

        Check("Python 脚本执行成功", result.Success,
            string.Join(" | ", new[] { result.Error, result.Details }.Where(s => !string.IsNullOrWhiteSpace(s))));
        Check("Python 数值输出可回传",
            result.Outputs.TryGetValue("Value", out var pythonValue) && pythonValue is double value && Math.Abs(value - 12) < 1e-6,
            result.Outputs.TryGetValue("Value", out var pythonValueText) ? pythonValueText?.ToString() : "无 Value 输出");
        Check("Python 文本输出可回传",
            result.Outputs.TryGetValue("Text", out var pythonText) && pythonText is string text
            && text.StartsWith("py:4", StringComparison.Ordinal),
            result.Outputs.TryGetValue("Text", out var pythonTextRaw) ? pythonTextRaw?.ToString() : "无 Text 输出");
        Check("Python result 输出可回传",
            result.Outputs.TryGetValue("Result", out var pythonResult) && pythonResult?.ToString() == "done",
            result.Outputs.TryGetValue("Result", out var pythonResultRaw) ? pythonResultRaw?.ToString() : "无 Result 输出");
        Check("Python 日志可回传",
            result.Outputs.TryGetValue("Logs", out var pythonLogs) && pythonLogs is string logs && logs.Contains("hello-python"),
            result.Outputs.TryGetValue("Logs", out var pythonLogsRaw) ? pythonLogsRaw?.ToString() : "无 Logs 输出");

        var missing = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "python-missing",
            Node = new NodeDefinition { Name = "Python", TypeKey = "script.python" },
            Parameters = Parameters(
                ("PythonPath", "definitely-not-a-python-interpreter"),
                ("Script", "print('x')"),
                ("TimeoutMs", "5000"))
        });

        Check("Python 解释器缺失时给出失败信息",
            !missing.Success && missing.Error?.Contains("Python") == true, missing.Error);
    }

    private static async Task TestSaveImageAndExcel()
    {
        Console.WriteLine("\n[20] 存图与存 Excel");
        var folder = Path.Combine(Path.GetTempPath(), "VisionFlow-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);

        try
        {
            using var image = new Mat(24, 32, MatType.CV_8UC3, Scalar.All(90));
            var savedImage = await new SaveImageNode().ExecuteAsync(new NodeExecutionContext
            {
                RunId = "save-image",
                Node = new NodeDefinition { Name = "存图", TypeKey = "io.saveImage" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = image },
                Parameters = Parameters(
                    ("Folder", folder),
                    ("FileName", "smoke_{workflow}"),
                    ("Format", "JPG"),
                    ("Quality", "70"))
            });

            Check("存图节点执行成功", savedImage.Success, savedImage.Error);
            var savedPath = savedImage.Outputs["Path"] as string;
            Check("存图文件已生成", savedPath is not null && File.Exists(savedPath), savedPath);
            Check("存图扩展名符合设置", savedPath?.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) == true, savedPath);
            Check("存图输出文件大小", savedImage.Outputs["FileSize"] is double size && size > 0,
                savedImage.Outputs["FileSize"]?.ToString());

            var snapshots = new ConcurrentDictionary<string, NodeOutputSnapshot>(StringComparer.Ordinal)
            {
                ["detect"] = new NodeOutputSnapshot
                {
                    NodeId = "detect",
                    NodeName = "颜色识别",
                    TypeKey = "vision.color",
                    Outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Score"] = 0.92,
                        ["Color"] = "红"
                    }
                }
            };

            var excelNode = new SaveExcelNode();
            var excelContext = new NodeExecutionContext
            {
                RunId = "run-excel",
                Node = new NodeDefinition { Name = "存Excel", TypeKey = "io.saveExcel" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Result"] = "PASS" },
                Parameters = Parameters(
                    ("Folder", folder),
                    ("FileName", "records.xlsx"),
                    ("Append", "true")),
                SharedState = new Dictionary<string, object?>
                {
                    [RunSharedKeys.WorkflowName] = "smoke-flow",
                    [RunSharedKeys.NodeOutputs] = snapshots
                }
            };

            var excel = await excelNode.ExecuteAsync(excelContext);
            Check("存 Excel 节点执行成功", excel.Success, excel.Error);

            var excelPath = excel.Outputs["Path"] as string;
            Check("Excel 文件已生成", excelPath is not null && File.Exists(excelPath), excelPath);

            if (excelPath is not null)
            {
                using var archive = ZipFile.OpenRead(excelPath);
                var sheet = archive.GetEntry("xl/worksheets/sheet1.xml");
                Check("Excel 包含工作表", sheet is not null);

                using var reader = new StreamReader(sheet!.Open(), Encoding.UTF8);
                var sheetXml = reader.ReadToEnd();

                Check("Excel 记录运行时间", sheetXml.Contains("运行时间"));
                Check("Excel 记录绑定节点数据",
                    sheetXml.Contains("颜色识别.Score") && sheetXml.Contains("0.92"),
                    "未找到颜色识别.Score");
                Check("Excel 写入最终结果", sheetXml.Contains("最终结果") && sheetXml.Contains("PASS"));
                Check("Excel 记录总行数为一", excel.Outputs["Rows"] is double rows && Math.Abs(rows - 1) < 1e-9,
                    excel.Outputs["Rows"]?.ToString());
            }

            var second = await excelNode.ExecuteAsync(excelContext);
            Check("Excel 追加写入返回累计行数",
                second.Success && second.Outputs["Rows"] is double totalRows && Math.Abs(totalRows - 2) < 1e-9,
                second.Outputs["Rows"]?.ToString());
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch
            {
                // 清理失败不影响测试结论。
            }
        }
    }

    private static void TestScriptCompletion()
    {
        Console.WriteLine("\n[21] C# 脚本智能提示");

        const string textCode = "var text = \"abc\";\ntext.";
        var textItems = ScriptCompletionService.GetCompletions(textCode, textCode.Length, string.Empty);
        Check("点号后返回成员补全列表", textItems.Count > 0, textItems.Count.ToString());
        Check("字符串变量补全包含 Length", textItems.Any(i => i.DisplayText == "Length"),
            string.Join(",", textItems.Take(8).Select(i => i.DisplayText)));
        Check("方法补全带参数签名", textItems.Any(i => i.DisplayText.StartsWith("Substring(", StringComparison.Ordinal)),
            string.Join(",", textItems.Take(8).Select(i => i.DisplayText)));
        Check("补全项标记属性种类", textItems.FirstOrDefault(i => i.DisplayText == "Length")?.Kind == "属性");

        const string numberCode = "var number = 123.45;\nnumber.";
        var numberItems = ScriptCompletionService.GetCompletions(numberCode, numberCode.Length, string.Empty);
        Check("数值变量补全包含 ToString", numberItems.Any(i => i.DisplayText.StartsWith("ToString(", StringComparison.Ordinal)),
            string.Join(",", numberItems.Take(8).Select(i => i.DisplayText)));

        const string prefixCode = "var count = 10;\nco";
        var prefixItems = ScriptCompletionService.GetCompletions(prefixCode, prefixCode.Length, string.Empty);
        Check("普通标识符前缀补全包含变量", prefixItems.Any(i => i.DisplayText == "count"),
            string.Join(",", prefixItems.Take(8).Select(i => i.DisplayText)));

        const string ctxCode = "ctx.";
        var ctxItems = ScriptCompletionService.GetCompletions(ctxCode, ctxCode.Length, string.Empty);
        Check("脚本上下文点号补全包含 GetInput",
            ctxItems.Any(i => i.DisplayText.StartsWith("GetInput", StringComparison.Ordinal)),
            string.Join(",", ctxItems.Take(10).Select(i => i.DisplayText)));
        Check("脚本上下文点号补全包含日志方法",
            ctxItems.Any(i => i.DisplayText.StartsWith("LogInfo", StringComparison.Ordinal)),
            string.Join(",", ctxItems.Take(10).Select(i => i.DisplayText)));

        const string mathCode = "Math.";
        var mathItems = ScriptCompletionService.GetCompletions(mathCode, mathCode.Length, string.Empty);
        Check("Math 点号补全包含 Abs",
            mathItems.Any(i => i.DisplayText.StartsWith("Abs(", StringComparison.Ordinal)),
            string.Join(",", mathItems.Take(10).Select(i => i.DisplayText)));

        Check("C# 与 Python 脚本同属脚本分类",
            new CSharpScriptNode().Descriptor.Category == "脚本"
            && new PythonScriptNode().Descriptor.Category == "脚本",
            $"{new CSharpScriptNode().Descriptor.Category}/{new PythonScriptNode().Descriptor.Category}");
    }

    private static void TestImageSourceSelection()
    {
        Console.WriteLine("\n[21b] 图像来源选择");

        var shared = new Dictionary<string, object?>();
        var snapshots = new ConcurrentDictionary<string, NodeOutputSnapshot>(StringComparer.Ordinal);
        snapshots["upstream"] = new NodeOutputSnapshot
        {
            NodeId = "upstream",
            NodeName = "上游",
            Outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = "upstream-image",
                ["Mask"] = "upstream-mask"
            }
        };
        shared[RunSharedKeys.NodeOutputs] = snapshots;

        var token = ImageSourceSelection.ParseToken("upstream|Mask");
        Check("图像来源标记可解析节点与端口", token is { NodeId: "upstream", Port: "Mask" }, token?.ToString());

        var resolved = ImageSourceSelection.Resolve("upstream|Mask", new Dictionary<string, object?>(), shared);
        Check("可从上游输出中选择图像", Equals(resolved, "upstream-mask"), resolved?.ToString());

        var inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = "wired-image" };
        ImageSourceSelection.RecordInputImage("upstream", inputs, shared);
        var recorded = ImageSourceSelection.Resolve(
            $"upstream|{ImageSourceSelection.InputImagePort}", inputs, shared);
        Check("可复用上游节点的输入图像", Equals(recorded, "wired-image"), recorded?.ToString());

        var node = new NodeDefinition { TypeKey = "vision.threshold" };
        node.Parameters[ImageSourceSelection.ParameterKey] = "upstream|Mask";
        var applied = ImageSourceSelection.Apply(node, inputs, shared);
        Check("运行时按下拉选择覆盖图像输入", Equals(applied["Image"], "upstream-mask"), applied["Image"]?.ToString());

        node.Parameters[ImageSourceSelection.ParameterKey] = ImageSourceSelection.AutoToken;
        var auto = ImageSourceSelection.Apply(node, inputs, shared);
        Check("默认自动沿用直接连线图像", ReferenceEquals(auto, inputs) && Equals(auto["Image"], "wired-image"),
            auto["Image"]?.ToString());
    }

    private static async Task TestRoiSupport()
    {
        Console.WriteLine("\n[22] 矩形 ROI");

        using var source = new Mat(80, 100, MatType.CV_8UC3, Scalar.All(200));
        var parameters = Parameters(
            ("RoiEnabled", "true"),
            ("RoiX", "10"),
            ("RoiY", "5"),
            ("RoiWidth", "30"),
            ("RoiHeight", "20"));

        using (var scope = RoiSupport.Apply(parameters, source))
        {
            Check("ROI 裁剪尺寸正确",
                scope.Image.Width == 30 && scope.Image.Height == 20,
                $"{scope.Image.Width}x{scope.Image.Height}");
            Check("ROI 标记为已启用", scope.HasRoi);

            var mapped = scope.Map(new Point(1, 2));
            Check("ROI 坐标映射回原图", mapped.X == 11 && mapped.Y == 7, $"{mapped.X},{mapped.Y}");

            var mappedRect = scope.Map(new Rect(2, 3, 8, 9));
            Check("ROI 矩形映射回原图",
                mappedRect.X == 12 && mappedRect.Y == 8 && mappedRect.Width == 8 && mappedRect.Height == 9,
                mappedRect.ToString());
        }

        using (var full = RoiSupport.Apply(
                   Parameters(("RoiEnabled", "false"), ("RoiWidth", "30"), ("RoiHeight", "20")), source))
        {
            Check("未启用 ROI 时保持整图",
                !full.HasRoi && full.Image.Width == 100 && full.Image.Height == 80,
                $"{full.Image.Width}x{full.Image.Height}");
        }

        using (var clamped = RoiSupport.Apply(
                   Parameters(
                       ("RoiEnabled", "true"),
                       ("RoiX", "90"),
                       ("RoiY", "70"),
                       ("RoiWidth", "500"),
                       ("RoiHeight", "500")), source))
        {
            Check("ROI 越界时自动收敛到图像内",
                clamped.Image.Width == 10 && clamped.Image.Height == 10,
                $"{clamped.Image.Width}x{clamped.Image.Height}");
        }

        var threshold = await new ThresholdNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "roi-threshold",
            Node = new NodeDefinition { Name = "二值化", TypeKey = "image.threshold" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = source },
            Parameters = parameters
        });

        Check("二值化节点在 ROI 上执行", threshold.Success, threshold.Error);
        Check("二值化输出为 ROI 尺寸",
            threshold.Outputs["Image"] is OpenCvImagePayload payload
            && payload.Width == 30 && payload.Height == 20,
            threshold.Outputs["Image"] is OpenCvImagePayload payloadSize
                ? $"{payloadSize.Width}x{payloadSize.Height}"
                : "无图像输出");
        Check("二值化记录 ROI 指标",
            threshold.Metrics.TryGetValue("RoiApplied", out var roiApplied) && Math.Abs(roiApplied - 1) < 1e-9
            && threshold.Metrics.TryGetValue("RoiWidth", out var roiWidth) && Math.Abs(roiWidth - 30) < 1e-9,
            threshold.Metrics.TryGetValue("RoiApplied", out var appliedText) ? appliedText.ToString() : "无 RoiApplied");
    }

    private static void TestYoloDescriptor()
    {
        Console.WriteLine("\n[23] YOLO 检测 / 分割描述符");

        var descriptor = new YoloDetectNode().Descriptor;
        Check("YOLO 描述符支持 ROI", descriptor.SupportsRoi);
        Check("YOLO 暴露分割掩码输出", descriptor.Outputs.Any(o => o.Name == "Mask"));
        Check("YOLO 暴露分割结果输出", descriptor.Outputs.Any(o => o.Name == "Segments"));
        Check("YOLO 暴露任务类型输出", descriptor.Outputs.Any(o => o.Name == "TaskType"));
        Check("YOLO 暴露掩码像素数输出", descriptor.Outputs.Any(o => o.Name == "MaskArea"));

        Check("YOLO 暴露像素置信度参数",
            descriptor.Parameters.Any(p => p.Key == "PixelConfidence"));
        Check("YOLO 暴露任务模式参数",
            descriptor.Parameters.FirstOrDefault(p => p.Key == "Task")?.Options.Contains("实例分割") == true);
        Check("YOLO 暴露 NMS 阈值参数",
            descriptor.Parameters.Any(p => p.Key == "NmsThreshold"));
        Check("YOLO 暴露 ROI 参数",
            descriptor.Parameters.Any(p => p.Key == RoiSupport.EnabledKey)
            && descriptor.Parameters.Any(p => p.Key == RoiSupport.WidthKey));
    }

    private static void TestNewVisionNodesRegistered()
    {
        Console.WriteLine("\n[24] 相机 / 视觉工具节点注册");

        var registry = new AlgorithmRegistry();
        registry.ScanAssembly(typeof(ImageSourceNode).Assembly);

        foreach (var (key, name) in new[]
                 {
                     ("image.camera", "相机取图"),
                     ("vision.contourtemplate", "轮廓匹配"),
                     ("vision.positioncorrection", "位置修正"),
                     ("vision.ocr", "字符识别"),
                     ("vision.geometry", "几何特征"),
                     ("vision.caliper", "卡尺测量"),
                     ("vision.measure", "几何测量"),
                     ("vision.calibration", "标定与位姿"),
                     ("vision.defect", "缺陷检测"),
                     ("logic.loopinput", "循环输入"),
                     ("logic.loopoutput", "循环输出")
                 })
        {
            Check($"注册表包含{name}节点", registry.Find(key) is not null, key);
        }

        var camera = registry.Find("image.camera");
        Check("相机节点暴露相机序号参数", camera?.Parameters.Any(p => p.Key == "CameraIndex") == true);
        Check("相机节点可启用 YOLO", camera?.Parameters.Any(p => p.Key == "EnableYolo") == true);
        Check("相机节点输出检测结果", camera?.Outputs.Any(o => o.Name == "Detections") == true);

        var loop = registry.Find("logic.loop");
        Check("循环节点标记支持子工作流", loop?.SupportsSubWorkflow == true);
        Check("旧循环结束节点已隐藏", registry.Find("logic.loopend")?.Hidden == true);
        Check("轮廓匹配支持学习模板", registry.Find("vision.contourtemplate")?.SupportsTemplate == true);

        var ocr = registry.Find("vision.ocr");
        Check("字符识别输出文本与区域", ocr?.Outputs.Any(o => o.Name == "Text") == true
                                     && ocr?.Outputs.Any(o => o.Name == "Regions") == true);
        Check("轮廓匹配输出位姿", registry.Find("vision.contourtemplate")?.Outputs.Any(o => o.Name == "Pose") == true);
    }

    private static async Task TestUnifiedLoopSubWorkflow()
    {
        Console.WriteLine("\n[25] 循环节点内置子工作流");

        var workflow = new WorkflowDefinition { Name = "embedded-loop" };
        var loop = AddNode(workflow, "循环", "logic.loop");
        loop.Parameters["Count"] = "3";
        var downstream = AddNode(workflow, "下游");
        AddEdge(workflow, loop, downstream);

        var sub = new WorkflowDefinition { Name = "循环体" };
        var loopInput = AddNode(sub, "循环输入", "logic.loopinput");
        var body = AddNode(sub, "处理");
        var loopOutput = AddNode(sub, "循环输出", "logic.loopoutput");
        AddEdge(sub, loopInput, body);
        AddEdge(sub, loopInput, body, "Index");
        AddEdge(sub, loopInput, body, "Total");
        AddEdge(sub, body, loopOutput);
        loop.SubWorkflow = sub;

        var bodyRuns = 0;
        var inputRuns = 0;
        var downstreamRuns = 0;
        var indexes = new List<double>();

        var summary = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions { RunId = "run-embedded-loop", ExecuteIndependentNodesInParallel = false },
            (node, inputs, progress, token) =>
            {
                if (node.TypeKey == "logic.loopinput")
                {
                    inputRuns++;
                }

                if (node.Name == "处理")
                {
                    bodyRuns++;
                    if (inputs.TryGetValue("Index", out var index) && index is double value)
                    {
                        indexes.Add(value);
                    }

                    return Task.FromResult(NodeResult.Ok(
                        new Dictionary<string, object?>
                        {
                            ["Image"] = new FakeImage("处理"),
                            ["Data"] = "iteration"
                        },
                        new FakeImage("处理")));
                }

                if (node.Name == "下游")
                {
                    downstreamRuns++;
                }

                return Task.FromResult(NodeResult.Ok(new Dictionary<string, object?>
                {
                    ["Image"] = new FakeImage(node.Name)
                }, new FakeImage(node.Name)));
            },
            new RecordingObserver(),
            new PauseController());

        Check("内置循环运行完成", summary.Status == RunStatus.Completed, summary.Error);
        Check("循环体执行 3 次", bodyRuns == 3, bodyRuns.ToString());
        Check("循环输入节点由调度器注入", inputRuns == 0, inputRuns.ToString());
        Check("每轮 Index 依次为 0/1/2", indexes.SequenceEqual(new[] { 0d, 1d, 2d }), string.Join(",", indexes));
        Check("下游只执行一次", downstreamRuns == 1, downstreamRuns.ToString());

        var loopSummary = summary.Nodes.SingleOrDefault(n => n.NodeId == loop.Id);
        Check("循环汇总记录完成轮次",
            loopSummary is not null
            && loopSummary.Metrics.TryGetValue("Iterations", out var iterations)
            && Math.Abs(iterations - 3) < 1e-9,
            loopSummary?.Metrics.TryGetValue("Iterations", out var value) == true ? value.ToString() : "无指标");
        Check("主流程收到循环输出",
            loopSummary?.Outputs.TryGetValue("Iterations", out var outputIterations) == true
            && outputIterations is double outputValue
            && Math.Abs(outputValue - 3) < 1e-9,
            loopSummary?.Outputs.TryGetValue("Iterations", out var outputText) == true ? outputText?.ToString() : "无输出");
        Check("下游读取到循环图像",
            loopSummary?.Outputs.TryGetValue("Image", out var image) == true && image is IImagePayload);
    }

    private static void TestPoseCorrectionAndRoi()
    {
        Console.WriteLine("\n[26] 位置修正与 ROI 跟随");

        var translated = new PoseOffset { DeltaX = 10, DeltaY = 5 };
        var rect = translated.Transform(new Rect(10, 10, 40, 20), 200, 100);
        Check("平移位姿移动 ROI", rect.X == 20 && rect.Y == 15 && rect.Width == 40 && rect.Height == 20,
            rect.ToString());

        var rotated = new PoseOffset { AngleDegrees = 90, ReferenceX = 50, ReferenceY = 50 };
        var rotatedRect = rotated.Transform(new Rect(40, 40, 20, 20), 200, 100);
        Check("旋转位姿取轴对齐包围盒",
            rotatedRect.X == 40 && rotatedRect.Y == 40 && rotatedRect.Width == 20 && rotatedRect.Height == 20,
            rotatedRect.ToString());

        using var source = new Mat(100, 200, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(source, new Rect(70, 5, 40, 30), Scalar.All(255), -1);

        var roiParameters = Parameters(
            ("RoiEnabled", "true"),
            ("RoiX", "10"),
            ("RoiY", "5"),
            ("RoiWidth", "40"),
            ("RoiHeight", "30"));

        using (var before = RoiSupport.Apply(roiParameters, source))
        {
            Check("未应用位姿时 ROI 保持原位置", Cv2.Mean(before.Image).Val0 < 1,
                Cv2.Mean(before.Image).Val0.ToString("0.###"));
        }

        using (var after = RoiSupport.Apply(roiParameters, source, new PoseOffset { DeltaX = 60 }))
        {
            Check("位置修正后 ROI 跟随目标", Math.Abs(Cv2.Mean(after.Image).Val0 - 255) < 1e-6,
                Cv2.Mean(after.Image).Val0.ToString("0.###"));
        }

        var rotatedRoiParameters = Parameters(
            ("RoiEnabled", "true"), ("RoiShape", RoiSupport.RectangleShape),
            ("RoiX", "30"), ("RoiY", "40"), ("RoiWidth", "40"), ("RoiHeight", "20"));
        using (var rotatedRoi = RoiSupport.Apply(rotatedRoiParameters, source, new PoseOffset { AngleDegrees = 90 }))
        {
            Check("ROI 旋转围绕绘制区域中心", rotatedRoi.Rect == new Rect(40, 30, 20, 40),
                rotatedRoi.Rect.ToString());
        }

        var shared = new Dictionary<string, object?>();
        var correction = new PositionCorrectionNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "run-pose",
            Node = new NodeDefinition { Name = "位置修正", TypeKey = "vision.positioncorrection" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = source,
                ["Pose"] = "{\"dx\":10,\"dy\":-2,\"angle\":1.5,\"scale\":1.02}"
            },
            Parameters = Parameters(("ExtraX", "5"), ("ExtraY", "1")),
            SharedState = shared
        }).GetAwaiter().GetResult();

        Check("位置修正输出偏移",
            correction.Success
            && correction.Outputs.TryGetValue("DX", out var dx) && dx is double deltaX && Math.Abs(deltaX - 15) < 1e-9
            && correction.Outputs.TryGetValue("DY", out var dy) && dy is double deltaY && Math.Abs(deltaY + 1) < 1e-9,
            correction.Outputs.TryGetValue("DX", out var dxText) ? dxText?.ToString() : correction.Error);
        Check("位置修正写入运行共享状态",
            shared.TryGetValue(RunSharedKeys.PoseCorrection, out var pose) && pose is PoseOffset offset
            && Math.Abs(offset.DeltaX - 15) < 1e-9 && Math.Abs(offset.DeltaY + 1) < 1e-9,
            pose?.ToString());
    }

    private static async Task TestGeometryNodes()
    {
        Console.WriteLine("\n[27] 几何特征：轮廓与四边形");

        using var image = new Mat(120, 160, MatType.CV_8UC3, Scalar.All(0));
        Cv2.Rectangle(image, new Rect(30, 30, 70, 50), Scalar.All(255), -1);

        var contour = await new GeometryFeatureNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "geometry-contour",
            Node = new NodeDefinition { Name = "几何特征", TypeKey = "vision.geometry" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = image },
            Parameters = Parameters(("Feature", "轮廓"), ("MinArea", "300"), ("Draw", "true"))
        });

        Check("轮廓检测执行成功", contour.Success, contour.Error);
        Check("轮廓数量为 1", contour.Outputs.TryGetValue("Count", out var count) && count is int countValue && countValue == 1,
            contour.Outputs.TryGetValue("Count", out var countText) ? countText?.ToString() : "无 Count");
        Check("轮廓中心接近矩形中心",
            contour.Outputs.TryGetValue("X", out var cx) && cx is double centerX && Math.Abs(centerX - 65) <= 2
            && contour.Outputs.TryGetValue("Y", out var cy) && cy is double centerY && Math.Abs(centerY - 55) <= 2,
            $"{contour.Outputs.GetValueOrDefault("X")},{contour.Outputs.GetValueOrDefault("Y")}");
        Check("轮廓明细为 JSON",
            contour.Outputs.TryGetValue("Details", out var contourDetails) && contourDetails is string contourJson
            && contourJson.Contains("contour", StringComparison.Ordinal));

        var quad = await new GeometryFeatureNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "geometry-quad",
            Node = new NodeDefinition { Name = "几何特征", TypeKey = "vision.geometry" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = image },
            Parameters = Parameters(("Feature", "四边形"), ("MinArea", "300"), ("Draw", "true"))
        });

        Check("四边形检测执行成功", quad.Success, quad.Error);
        Check("四边形数量为 1", quad.Outputs.TryGetValue("Count", out var quadCount) && quadCount is int qc && qc == 1,
            quad.Outputs.TryGetValue("Count", out var quadCountText) ? quadCountText?.ToString() : "无 Count");
        Check("四边形明细包含角点",
            quad.Outputs.TryGetValue("Details", out var quadDetails) && quadDetails is string quadJson
            && quadJson.Contains("quadrilateral", StringComparison.Ordinal) && quadJson.Contains("points", StringComparison.Ordinal));
        Check("四边形宽度接近矩形宽度",
            quad.Outputs.TryGetValue("Width", out var width) && width is double quadWidth && quadWidth > 40,
            quad.Outputs.GetValueOrDefault("Width")?.ToString());
    }

    private static async Task TestCaliperNode()
    {
        Console.WriteLine("\n[28] 亚像素卡尺");

        using var image = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(image, new Rect(20, 0, 24, 64), Scalar.All(255), -1);

        var result = await new CaliperNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "caliper",
            Node = new NodeDefinition { Name = "卡尺测量", TypeKey = "vision.caliper" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = image },
            Parameters = Parameters(
                ("Direction", "水平扫描"),
                ("Polarity", "任意"),
                ("GradientThreshold", "10"),
                ("MinDistance", "1"),
                ("Select", "第一条"),
                ("MinWidth", "10"),
                ("MaxWidth", "30"),
                ("Draw", "true"))
        });

        Check("卡尺执行成功", result.Success, result.Error);
        Check("检测到至少两条边缘",
            result.Outputs.TryGetValue("EdgeCount", out var edgeCount) && edgeCount is int edges && edges >= 2,
            result.Outputs.GetValueOrDefault("EdgeCount")?.ToString());
        Check("边缘对距离接近带宽",
            result.Outputs.TryGetValue("Distance", out var distance) && distance is double width
            && Math.Abs(width - 24) <= 1.5,
            result.Outputs.GetValueOrDefault("Distance")?.ToString());
        Check("边缘对满足下限与上限",
            result.Outputs.TryGetValue("Passed", out var passed) && passed is double passValue && Math.Abs(passValue - 1) < 1e-9,
            result.Outputs.GetValueOrDefault("Passed")?.ToString());
    }

    private static async Task TestContourTemplateNode()
    {
        Console.WriteLine("\n[29] 轮廓匹配与模板学习");

        var folder = Path.Combine(Path.GetTempPath(), "VisionFlow-template-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);

        try
        {
            using var pattern = new Mat(30, 40, MatType.CV_8UC3, Scalar.All(0));
            Cv2.Rectangle(pattern, new Rect(4, 4, 32, 22), Scalar.All(255), -1);
            Cv2.Circle(pattern, new Point(14, 15), 5, new Scalar(80, 80, 80), -1);

            var templatePath = Path.Combine(folder, "template.png");
            Cv2.ImWrite(templatePath, pattern);

            using var search = new Mat(160, 200, MatType.CV_8UC3, Scalar.All(0));
            using (var target = new Mat(search,
                       new Rect(110, 70, pattern.Width, pattern.Height)))
            {
                pattern.CopyTo(target);
            }

            var result = await new ContourTemplateNode().ExecuteAsync(new NodeExecutionContext
            {
                RunId = "contour-template",
                Node = new NodeDefinition { Name = "轮廓匹配", TypeKey = "vision.contourtemplate" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = search },
                Parameters = Parameters(
                    ("TemplatePath", templatePath),
                    ("ReferenceX", "130"),
                    ("ReferenceY", "85"),
                    ("MinScore", "0.5"),
                    ("AngleRange", "0"),
                    ("AngleStep", "2"),
                    ("ScaleMin", "1"),
                    ("ScaleMax", "1"),
                    ("ScaleStep", "0.05"),
                    ("UseEdges", "true"),
                    ("Draw", "true"))
            });

            Check("轮廓匹配执行成功", result.Success, result.Error);
            Check("匹配分数高于阈值",
                result.Outputs.TryGetValue("Score", out var score) && score is double scoreValue && scoreValue > 0.5,
                result.Outputs.GetValueOrDefault("Score")?.ToString());
            Check("匹配中心定位到目标位置",
                result.Outputs.TryGetValue("X", out var x) && x is double foundX && Math.Abs(foundX - 130) <= 2
                && result.Outputs.TryGetValue("Y", out var y) && y is double foundY && Math.Abs(foundY - 85) <= 2,
                $"{result.Outputs.GetValueOrDefault("X")},{result.Outputs.GetValueOrDefault("Y")}");

            var pose = PoseOffset.FromJson(result.Outputs.GetValueOrDefault("Pose") as string);
            Check("轮廓匹配输出位姿为零偏移",
                Math.Abs(pose.DeltaX) <= 2 && Math.Abs(pose.DeltaY) <= 2,
                pose.ToJson());
            Check("轮廓匹配判定合格",
                result.Outputs.TryGetValue("Passed", out var passed) && passed is double passedValue
                && Math.Abs(passedValue - 1) < 1e-9,
                result.Outputs.GetValueOrDefault("Passed")?.ToString());

            // 多模板模式：两张模板共同参与搜索。
            var secondPath = Path.Combine(folder, "template2.png");
            Cv2.ImWrite(secondPath, pattern);

            var multi = await new ContourTemplateNode().ExecuteAsync(new NodeExecutionContext
            {
                RunId = "contour-template-multi",
                Node = new NodeDefinition { Name = "轮廓匹配", TypeKey = "vision.contourtemplate" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = search },
                Parameters = Parameters(
                    ("TemplatePath", templatePath),
                    ("MatchMode", "多模板"),
                    ("TemplateGroup", secondPath),
                    ("ReferenceX", "130"),
                    ("ReferenceY", "85"),
                    ("MinScore", "0.5"),
                    ("AngleRange", "0"),
                    ("AngleStep", "2"),
                    ("ScaleMin", "1"),
                    ("ScaleMax", "1"),
                    ("ScaleStep", "0.05"),
                    ("UseEdges", "true"),
                    ("Draw", "false"),
                    // 模板已存在时应忽略 ROI，以整幅图像搜索。
                    ("RoiEnabled", "true"),
                    ("RoiX", "0"),
                    ("RoiY", "0"),
                    ("RoiWidth", "50"),
                    ("RoiHeight", "50"))
            });

            Check("多模板模式执行成功", multi.Success, multi.Error);
            Check("多模板模式加载两套模板",
                multi.Metrics.TryGetValue("Templates", out var templates) && Math.Abs(templates - 2) < 1e-9,
                multi.Metrics.GetValueOrDefault("Templates").ToString());
            Check("已有模板时默认整图搜索",
                multi.Outputs.TryGetValue("X", out var multiX) && multiX is double multiXValue
                && Math.Abs(multiXValue - 130) <= 2,
                multi.Outputs.GetValueOrDefault("X")?.ToString());
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch
            {
                // 清理失败不影响测试结论。
            }
        }
    }

    private static async Task TestRoundNineOutputsAndCategories()
    {
        Console.WriteLine("\n[44] 运行结果输出与节点分类");

        var workflow = new WorkflowDefinition { Name = "结果输出透传" };
        var node = AddNode(workflow, "指标节点", "test.node");
        var observer = new RecordingObserver();

        var summary = await new DagRunScheduler().RunAsync(
            workflow,
            new RunOptions { RunId = "outputs-run", FailFast = true },
            (_, _, _, _) => Task.FromResult(NodeResult.Ok(
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Score"] = 0.88,
                    ["Text"] = "OK"
                },
                null,
                new Dictionary<string, double> { ["Score"] = 0.88 })),
            observer,
            new PauseController());

        Check("结果透传流程执行成功", summary.Status == RunStatus.Completed, summary.Error);

        var state = observer.States.LastOrDefault(s =>
            s.NodeId == node.Id && s.Status == NodeRunStatus.Succeeded);
        Check("节点状态携带输出端口数据",
            state is not null
            && state.Outputs.TryGetValue("Text", out var stateText)
            && stateText as string == "OK",
            state is null ? "无节点状态" : string.Join(",", state.Outputs.Keys));

        var nodeSummary = summary.Nodes.Single(n => n.NodeId == node.Id);
        Check("运行汇总携带输出端口数据",
            nodeSummary.Outputs.GetValueOrDefault("Text") as string == "OK",
            string.Join(",", nodeSummary.Outputs.Keys));

        var registry = new AlgorithmRegistry();
        registry.ScanAssembly(typeof(ImageSourceNode).Assembly);

        Check("变量运算归入数据分类", registry.Find("logic.variable")?.Category == "数据");
        Check("数据订阅归入逻辑分类", registry.Find("logic.subscribe")?.Category == "逻辑");
        Check("字符串处理归入数据分类", registry.Find("logic.string")?.Category == "数据");
        Check("标定与位姿归入标定分类", registry.Find("vision.calibration")?.Category == "标定");
        Check("多点标定归入标定分类", registry.Find("vision.multipointcalibration")?.Category == "标定");
        Check("标定纠偏归入标定分类", registry.Find("vision.calibrationcorrection")?.Category == "标定");

        var contour = registry.Find("vision.contourtemplate");
        Check("轮廓匹配默认单模板",
            string.Equals(contour?.Parameters.FirstOrDefault(p => p.Key == "MatchMode")?.DefaultValue,
                "单模板", StringComparison.Ordinal));
        Check("轮廓匹配提供多模板列表参数",
            contour?.Parameters.Any(p => p.Key == "TemplateGroup") == true);
    }

    private static async Task TestCalibrationNode()
    {
        Console.WriteLine("\n[30] 标定与位姿解算");

        var shared = new Dictionary<string, object?>();
        var translation = await new CalibrationNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calibration-translation",
            Node = new NodeDefinition { Name = "标定与位姿", TypeKey = "vision.calibration" },
            Parameters = Parameters(
                ("Mode", "平移"),
                ("Pairs", "0,0,10,20\n100,0,110,20\n0,100,10,120"),
                ("ApplyToDownstream", "true"),
                ("MaxRmse", "1")),
            SharedState = shared
        });

        Check("平移标定执行成功", translation.Success, translation.Error);
        Check("平移标定输出位移",
            translation.Outputs.TryGetValue("DX", out var dx) && dx is double deltaX && Math.Abs(deltaX - 10) < 1e-6
            && translation.Outputs.TryGetValue("DY", out var dy) && dy is double deltaY && Math.Abs(deltaY - 20) < 1e-6,
            $"{translation.Outputs.GetValueOrDefault("DX")},{translation.Outputs.GetValueOrDefault("DY")}");
        Check("平移标定残差为零",
            translation.Outputs.TryGetValue("RMSE", out var rmse) && rmse is double rmseValue && rmseValue < 1e-6,
            translation.Outputs.GetValueOrDefault("RMSE")?.ToString());
        Check("平移标定写入位置修正",
            shared.TryGetValue(RunSharedKeys.PoseCorrection, out var pose) && pose is PoseOffset offset
            && Math.Abs(offset.DeltaX - 10) < 1e-6 && Math.Abs(offset.DeltaY - 20) < 1e-6,
            pose?.ToString());

        var affine = await new CalibrationNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calibration-affine",
            Node = new NodeDefinition { Name = "标定与位姿", TypeKey = "vision.calibration" },
            Parameters = Parameters(
                ("Mode", "仿射"),
                ("Pairs", "0,0,10,20\n100,0,110,20\n0,100,10,120"),
                ("ApplyToDownstream", "false"),
                ("MaxRmse", "1"))
        });

        Check("仿射标定执行成功", affine.Success, affine.Error);
        Check("仿射标定恢复单位尺度与零角度",
            affine.Outputs.TryGetValue("Scale", out var scale) && scale is double scaleValue && Math.Abs(scaleValue - 1) < 1e-6
            && affine.Outputs.TryGetValue("Angle", out var angle) && angle is double angleValue && Math.Abs(angleValue) < 1e-6,
            $"{affine.Outputs.GetValueOrDefault("Scale")},{affine.Outputs.GetValueOrDefault("Angle")}");
        Check("仿射标定平移分量正确",
            affine.Outputs.TryGetValue("DX", out var affineDx) && affineDx is double affineX && Math.Abs(affineX - 10) < 1e-5
            && affine.Outputs.TryGetValue("DY", out var affineDy) && affineDy is double affineY && Math.Abs(affineY - 20) < 1e-5,
            $"{affine.Outputs.GetValueOrDefault("DX")},{affine.Outputs.GetValueOrDefault("DY")}");
    }

    private static async Task TestGeometryMeasureNode()
    {
        Console.WriteLine("\n[31] 几何测量");

        var node = new GeometryMeasureNode();
        var pointDistance = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "measure-point",
            Node = new NodeDefinition { Name = "几何测量", TypeKey = "vision.measure" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = "{\"kind\":\"point\",\"x\":0,\"y\":0}",
                ["B"] = "{\"kind\":\"point\",\"x\":3,\"y\":4}"
            },
            Parameters = Parameters(
                ("MeasureType", "点-点"),
                ("MinValue", "4"),
                ("MaxValue", "6"))
        });

        Check("点-点测量执行成功", pointDistance.Success, pointDistance.Error);
        Check("点-点距离计算正确",
            pointDistance.Outputs.TryGetValue("Value", out var distance) && distance is double distanceValue
            && Math.Abs(distanceValue - 5) < 1e-6,
            pointDistance.Outputs.GetValueOrDefault("Value")?.ToString());
        Check("测量值在范围内判定合格",
            pointDistance.Outputs.TryGetValue("Passed", out var passed) && passed is double passValue
            && Math.Abs(passValue - 1) < 1e-9,
            pointDistance.Outputs.GetValueOrDefault("Passed")?.ToString());

        var lineDistance = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "measure-line",
            Node = new NodeDefinition { Name = "几何测量", TypeKey = "vision.measure" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = "{\"kind\":\"line\",\"x1\":0,\"y1\":0,\"x2\":100,\"y2\":0}",
                ["B"] = "{\"kind\":\"line\",\"x1\":0,\"y1\":30,\"x2\":100,\"y2\":30}"
            },
            Parameters = Parameters(("MeasureType", "自动"), ("MinValue", "0"), ("MaxValue", "1000"))
        });

        Check("平行线自动识别为线-线测量",
            lineDistance.Success && lineDistance.Outputs.GetValueOrDefault("Type")?.ToString() == "线-线",
            lineDistance.Outputs.GetValueOrDefault("Type")?.ToString());
        Check("平行线距离计算正确",
            lineDistance.Outputs.TryGetValue("Value", out var lineGap) && lineGap is double gapValue
            && Math.Abs(gapValue - 30) < 1e-6,
            lineDistance.Outputs.GetValueOrDefault("Value")?.ToString());

        // A/B 直接连接“几何对象”（GeometryData），不再需要逐个连接 X/Y 指标。
        var typed = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "measure-typed",
            Node = new NodeDefinition { Name = "几何测量", TypeKey = "vision.measure" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = GeometryData.Point(0, 0),
                ["B"] = GeometryData.Point(3, 4)
            },
            Parameters = Parameters(("MeasureType", "自动"), ("MinValue", "4"), ("MaxValue", "6"))
        });

        Check("A/B 可直接接收几何对象",
            typed.Success && typed.Outputs.TryGetValue("Value", out var typedValue)
            && typedValue is double typedDistance && Math.Abs(typedDistance - 5) < 1e-6,
            typed.Success ? typed.Outputs.GetValueOrDefault("Value")?.ToString() : typed.Error);
        Check("几何测量输出统一的测量对象",
            typed.Outputs.GetValueOrDefault("Measurement") is MeasurementData measurement
            && measurement.Passed && measurement.A?.X == 0 && measurement.A?.Y == 0
            && measurement.B?.X == 3 && measurement.B?.Y == 4,
            typed.Outputs.GetValueOrDefault("Measurement")?.ToString());

        Check("几何测量描述符提供测量对象端口",
            node.Descriptor.Outputs.Any(p => p.Name == "Measurement" && p.DataType == "Measurement"));

        var parsedLine = GeometryData.Parse("{\"kind\":\"line\",\"x1\":1,\"y1\":2,\"x2\":5,\"y2\":7}");
        Check("几何对象可从旧版明细 JSON 解析",
            parsedLine is { IsLine: true } && parsedLine.X1 == 1 && parsedLine.Y2 == 7,
            parsedLine?.ToString());

        Check("几何特征描述符提供几何对象端口",
            new GeometryFeatureNode().Descriptor.Outputs.Any(p => p.Name == "Geometry" && p.DataType == "Geometry"));

        var parallel = new GeometryData { GeometryKind = "parallel", X1 = 0, Y1 = 0, X2 = 100, Y2 = 0 };
        Check("平行线结果按直线参与下游测量", parallel.IsLine);
    }

    private static async Task TestDefectInspectionNode()
    {
        Console.WriteLine("\n[32] 缺陷检测");

        using var reference = new Mat(120, 120, MatType.CV_8UC3, Scalar.All(255));
        using var current = reference.Clone();
        Cv2.Rectangle(current, new Rect(50, 50, 20, 20), Scalar.All(0), -1);

        var node = new DefectInspectionNode();
        var defect = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "defect",
            Node = new NodeDefinition { Name = "缺陷检测", TypeKey = "vision.defect" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = current,
                ["Reference"] = reference
            },
            Parameters = Parameters(
                ("Mode", "灰度差异"),
                ("Threshold", "25"),
                ("MinArea", "20"),
                ("MaxTotalArea", "0"),
                ("Align", "false"),
                ("Draw", "true"))
        });

        Check("缺陷检测执行成功", defect.Success, defect.Error);
        Check("检测到 1 个缺陷",
            defect.Outputs.TryGetValue("DefectCount", out var count) && count is int defectCount && defectCount == 1,
            defect.Outputs.GetValueOrDefault("DefectCount")?.ToString());
        Check("缺陷面积接近 20×20",
            defect.Outputs.TryGetValue("TotalArea", out var area) && area is double totalArea
            && Math.Abs(totalArea - 400) <= 40,
            defect.Outputs.GetValueOrDefault("TotalArea")?.ToString());
        Check("超过允许面积判定不合格",
            defect.Outputs.TryGetValue("Passed", out var passed) && passed is double passValue && Math.Abs(passValue) < 1e-9,
            defect.Outputs.GetValueOrDefault("Passed")?.ToString());

        var clean = await node.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "defect-clean",
            Node = new NodeDefinition { Name = "缺陷检测", TypeKey = "vision.defect" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = reference,
                ["Reference"] = reference
            },
            Parameters = Parameters(
                ("Mode", "灰度差异"),
                ("Threshold", "25"),
                ("MinArea", "20"),
                ("MaxTotalArea", "0"),
                ("Align", "false"),
                ("Draw", "false"))
        });

        Check("无差异图像判定合格",
            clean.Success
            && clean.Outputs.TryGetValue("DefectCount", out var cleanCount) && cleanCount is int cleanCountValue
            && cleanCountValue == 0
            && clean.Outputs.TryGetValue("Passed", out var cleanPassed) && cleanPassed is double cleanPass
            && Math.Abs(cleanPass - 1) < 1e-9,
            $"{clean.Outputs.GetValueOrDefault("DefectCount")}/{clean.Outputs.GetValueOrDefault("Passed")}");
    }

    private static async Task TestOcrExternalCommand()
    {
        Console.WriteLine("\n[33] 字符识别外部命令");

        using var image = new Mat(80, 240, MatType.CV_8UC3, Scalar.All(255));
        foreach (var x in new[] { 20, 60, 100 })
        {
            Cv2.Rectangle(image, new Rect(x, 25, 30, 20), Scalar.All(0), -1);
        }

        var result = await new OcrNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "ocr-command",
            Node = new NodeDefinition { Name = "字符识别", TypeKey = "vision.ocr" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = image },
            Parameters = Parameters(
                ("OcrCommand", "echo OCR_OK"),
                ("MinArea", "50"),
                ("RegionPadding", "2"),
                ("MinScore", "0.1"),
                ("Draw", "true"))
        });

        Check("字符识别外部命令执行成功", result.Success, result.Error);
        Check("定位到文字区域",
            result.Outputs.TryGetValue("RegionCount", out var regionCount) && regionCount is int count && count >= 1,
            result.Outputs.GetValueOrDefault("RegionCount")?.ToString());
        Check("外部命令文本被回传",
            result.Outputs.TryGetValue("Text", out var text) && text is string content
            && content.Contains("OCR_OK", StringComparison.Ordinal),
            text?.ToString());
        Check("识别到文本判定通过",
            result.Outputs.TryGetValue("Passed", out var passed) && passed is double passValue
            && Math.Abs(passValue - 1) < 1e-9,
            result.Outputs.GetValueOrDefault("Passed")?.ToString());
    }

    private static void TestRoundFiveNodeRegistration()
{
    Console.WriteLine("\n[34] 第五轮新增节点注册");

    var registry = new AlgorithmRegistry();
    registry.ScanAssembly(typeof(ImageSourceNode).Assembly);

    foreach (var key in new[]
             {
                 "ai.classify", "ai.segment", "ai.obb",
                 "vision.presence", "vision.count", "vision.classify", "vision.anomaly",
                 "image.illumination", "image.enhance", "image.colorconvert", "image.colorsplit",
                 "image.polarunwrap", "image.fuse", "image.sharpness",
                 "comm.udp", "comm.serial", "comm.modbus",
                 "logic.variable", "logic.subscribe", "logic.string", "logic.subflow"
             })
    {
        Check($"注册表包含 {key}", registry.Find(key) is not null, key);
    }

    Check("分类节点使用 ONNX 模型参数", registry.Find("ai.classify")?.Parameters.Any(p => p.Key == "ModelPath") == true);
    Check("旋转框节点支持角度输出", registry.Find("ai.obb")?.Parameters.Any(p => p.Key == "HasAngle") == true);
    Check("异常检测支持学习模板", registry.Find("vision.anomaly")?.SupportsTemplate == true);
    Check("子流程标记支持子工作流", registry.Find("logic.subflow")?.SupportsSubWorkflow == true);
    Check("串口节点暴露串口参数", registry.Find("comm.serial")?.Parameters.Any(p => p.Key == "BaudRate") == true);
    Check("Modbus 节点暴露寄存器参数", registry.Find("comm.modbus")?.Parameters.Any(p => p.Key == "Address") == true);
    Check("圆环展开暴露展开方式", registry.Find("image.polarunwrap")?.Parameters.Any(p => p.Key == "Mode") == true);
    Check("变量节点暴露表达式参数", registry.Find("logic.variable")?.Parameters.Any(p => p.Key == "Expression") == true);
}

private static async Task TestOrchestrationNodes()
{
    Console.WriteLine("\n[35] 可视化编排：变量 / 字符串 / 订阅 / 子流程");

    var shared = new ConcurrentDictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    var set = await new VariableNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "变量", TypeKey = "logic.variable" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = 10d },
        Parameters = Parameters(("Name", "count"), ("Mode", "设置")),
        SharedState = shared
    });
    Check("变量设置执行成功", set.Success, set.Error);
    Check("变量写入共享状态",
        shared.TryGetValue("var:count", out var storedCount) && storedCount is double storedValue && Math.Abs(storedValue - 10) < 1e-9,
        shared.TryGetValue("var:count", out var rawCount) ? rawCount?.ToString() : "未写入");
    Check("变量输出数值", set.Outputs.TryGetValue("Value", out var setValue) && setValue is double setNumber && Math.Abs(setNumber - 10) < 1e-9);

    var expression = await new VariableNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "变量", TypeKey = "logic.variable" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = 5d, ["B"] = 3d },
        Parameters = Parameters(("Name", "total"), ("Mode", "表达式"), ("Expression", "count * 2 + a + b")),
        SharedState = shared
    });
    Check("变量表达式引用已有变量",
        expression.Success && expression.Outputs.TryGetValue("Value", out var totalValue)
        && totalValue is double total && Math.Abs(total - 28) < 1e-9,
        expression.Error ?? expression.Outputs.GetValueOrDefault("Value")?.ToString());

    var division = await new VariableNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "变量", TypeKey = "logic.variable" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = 7d, ["B"] = 2d },
        Parameters = Parameters(("Name", "ratio"), ("Mode", "四则运算"), ("Operator", "除")),
        SharedState = shared
    });
    Check("变量四则运算结果正确",
        division.Success && division.Outputs.TryGetValue("Value", out var ratioValue)
        && ratioValue is double ratio && Math.Abs(ratio - 3.5) < 1e-9,
        division.Error ?? division.Outputs.GetValueOrDefault("Value")?.ToString());

    var concat = await new StringProcessNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "字符串", TypeKey = "logic.string" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = "AB", ["B"] = "CD" },
        Parameters = Parameters(("Mode", "拼接"), ("Separator", "-"))
    });
    Check("字符串拼接结果正确", concat.Success && concat.Outputs.GetValueOrDefault("Text") as string == "AB-CD",
        concat.Error ?? concat.Outputs.GetValueOrDefault("Text")?.ToString());

    var regex = await new StringProcessNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "字符串", TypeKey = "logic.string" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = "SN:AB-1234" },
        Parameters = Parameters(("Mode", "正则提取"), ("Pattern", @"\w+-\d+"))
    });
    Check("字符串正则提取结果正确",
        regex.Success && regex.Outputs.GetValueOrDefault("Text") as string == "AB-1234"
        && regex.Outputs.GetValueOrDefault("MatchCount") is double count && Math.Abs(count - 1) < 1e-9,
        regex.Error ?? regex.Outputs.GetValueOrDefault("Text")?.ToString());

    var replace = await new StringProcessNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "字符串", TypeKey = "logic.string" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = "ABCabc" },
        Parameters = Parameters(("Mode", "替换"), ("Old", "abc"), ("New", "x"), ("IgnoreCase", "true"))
    });
    Check("字符串替换忽略大小写", replace.Success && replace.Outputs.GetValueOrDefault("Text") as string == "xx",
        replace.Error ?? replace.Outputs.GetValueOrDefault("Text")?.ToString());

    var snapshots = new ConcurrentDictionary<string, NodeOutputSnapshot>(StringComparer.Ordinal);
    snapshots["n1"] = new NodeOutputSnapshot
    {
        NodeId = "n1",
        NodeName = "识别1",
        TypeKey = "vision.ocr",
        Outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Text"] = "HELLO",
            ["Value"] = 42d
        }
    };

    var subscribeShared = new ConcurrentDictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
    {
        [RunSharedKeys.NodeOutputs] = snapshots
    };

    var subscribe = await new SubscribeNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "订阅", TypeKey = "logic.subscribe" },
        Parameters = Parameters(("Binding", "识别1.Text")),
        SharedState = subscribeShared
    });
    Check("数据订阅按节点名读取端口",
        subscribe.Success && subscribe.Outputs.GetValueOrDefault("Text") as string == "HELLO"
        && subscribe.Outputs.GetValueOrDefault("Found") is double found && Math.Abs(found - 1) < 1e-9,
        subscribe.Error ?? subscribe.Outputs.GetValueOrDefault("Message")?.ToString());

    var subscribeById = await new SubscribeNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "订阅", TypeKey = "logic.subscribe" },
        Parameters = Parameters(("Binding", "n1.Value")),
        SharedState = subscribeShared
    });
    Check("数据订阅按节点 ID 读取端口",
        subscribeById.Success && subscribeById.Outputs.GetValueOrDefault("Value") is double subscribeValue
        && Math.Abs(subscribeValue - 42) < 1e-9,
        subscribeById.Error ?? subscribeById.Outputs.GetValueOrDefault("Value")?.ToString());

    var subscribeMissing = await new SubscribeNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "订阅", TypeKey = "logic.subscribe" },
        Parameters = Parameters(("Binding", "不存在.Text"), ("Default", "N/A")),
        SharedState = subscribeShared
    });
    Check("数据订阅缺失时输出默认值",
        subscribeMissing.Success && subscribeMissing.Outputs.GetValueOrDefault("Text") as string == "N/A"
        && subscribeMissing.Outputs.GetValueOrDefault("Found") is double missFound && Math.Abs(missFound) < 1e-9);

    var prefixCondition = await new ConditionNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "条件", TypeKey = "logic.condition" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Value"] = "ABC-123" },
        Parameters = Parameters(("Operator", "开头是"), ("CompareValue", "abc"))
    });
    Check("条件支持前缀分支",
        prefixCondition.Success && prefixCondition.Outputs.GetValueOrDefault("Result") as string == "true",
        prefixCondition.Error);

    var regexCondition = await new ConditionNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "条件", TypeKey = "logic.condition" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Value"] = "ABC-123" },
        Parameters = Parameters(("Operator", "正则匹配"), ("CompareValue", @"^ABC-\d+$"))
    });
    Check("条件支持正则分支",
        regexCondition.Success && regexCondition.Outputs.GetValueOrDefault("Result") as string == "true",
        regexCondition.Error);

    var notContains = await new ConditionNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "orchestration",
        Node = new NodeDefinition { Name = "条件", TypeKey = "logic.condition" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Value"] = "ABC-123" },
        Parameters = Parameters(("Operator", "不包含"), ("CompareValue", "xyz"))
    });
    Check("条件支持不包含分支",
        notContains.Success && notContains.Outputs.GetValueOrDefault("Result") as string == "true",
        notContains.Error);

    var subWorkflow = new WorkflowDefinition { Name = "组合检测子流程" };
    var subInput = AddNode(subWorkflow, "子流程输入", "logic.loopinput");
    var subMiddle = AddNode(subWorkflow, "内部处理", "test.node");
    var subOutput = AddNode(subWorkflow, "子流程输出", "logic.loopoutput");
    AddEdge(subWorkflow, subInput, subMiddle);
    AddEdge(subWorkflow, subMiddle, subOutput);

    var root = new WorkflowDefinition { Name = "组合流程" };
    var subflowNode = AddNode(root, "组合检测", "logic.subflow");
    subflowNode.SubWorkflow = subWorkflow;
    var after = AddNode(root, "后置检测", "test.node");
    AddEdge(root, subflowNode, after);

    var executed = new List<string>();
    var summary = await new DagRunScheduler().RunAsync(
        root,
        new RunOptions { RunId = "subflow-run", FailFast = true },
        (node, inputs, progress, token) =>
        {
            lock (executed)
            {
                executed.Add(node.Name);
            }

            var image = new FakeImage(node.Name);
            return Task.FromResult(NodeResult.Ok(
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Image"] = image,
                    ["Data"] = node.Name
                },
                image));
        },
        new RecordingObserver(),
        new PauseController());

    Check("子流程整体执行成功", summary.Status == RunStatus.Completed, summary.Error);
    Check("子流程内部节点被执行", executed.Contains("内部处理") && executed.Contains("子流程输出"), string.Join(",", executed));
    Check("子流程节点状态成功", summary.Nodes.Single(n => n.NodeId == subflowNode.Id).Status == NodeRunStatus.Succeeded);
    Check("子流程输出传递到下游", summary.Nodes.Single(n => n.NodeId == after.Id).Status == NodeRunStatus.Succeeded);
}

private static async Task TestImageProcessingNodes()
{
    Console.WriteLine("\n[36] 图像与颜色处理执行");

    using var source = new Mat(96, 96, MatType.CV_8UC3, new Scalar(70, 110, 150));
    Cv2.Circle(source, new Point(48, 48), 30, new Scalar(220, 220, 220), -1);

    var illumination = await new IlluminationCorrectionNode().ExecuteAsync(ImageContext(
        "image.illumination", source, Parameters(("Mode", "高斯背景"), ("Kernel", "31"))));
    Check("光照校正输出图像",
        illumination.Success && illumination.Outputs.GetValueOrDefault("Image") is IImagePayload,
        illumination.Error);

    var enhance = await new ImageEnhanceNode().ExecuteAsync(ImageContext(
        "image.enhance", source, Parameters(("Mode", "伽马"), ("Gamma", "1.8"))));
    Check("图像增强输出图像",
        enhance.Success && enhance.Outputs.GetValueOrDefault("Image") is IImagePayload,
        enhance.Error);

    var convert = await new ColorConvertNode().ExecuteAsync(ImageContext(
        "image.colorconvert", source, Parameters(("Mode", "灰度"))));
    Check("颜色转换输出单通道图像",
        convert.Success && convert.Outputs.GetValueOrDefault("Image") is IImagePayload payload && payload.Channels == 1,
        convert.Error);

    var split = await new ColorSplitNode().ExecuteAsync(ImageContext(
        "image.colorsplit", source, Parameters(("ColorSpace", "HSV"), ("MinS", "30"), ("MinV", "30"))));
    Check("颜色分割输出掩膜", split.Success && split.Outputs.GetValueOrDefault("Mask") is not null, split.Error);

    var polar = await new PolarUnwrapNode().ExecuteAsync(ImageContext(
        "image.polarunwrap", source, Parameters(("Mode", "圆环展开"), ("OutputWidth", "128"), ("OutputHeight", "64"))));
    Check("圆环展开输出图像",
        polar.Success && polar.Outputs.GetValueOrDefault("Image") is IImagePayload polarImage
        && polarImage.Width == 128 && polarImage.Height == 64,
        polar.Error);

    using var second = source.Clone();
    var fuse = await new ImageFuseNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "image-run",
        Node = new NodeDefinition { Name = "图像融合", TypeKey = "image.fuse" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["A"] = source.Clone(),
            ["B"] = second
        },
        Parameters = Parameters(("Mode", "加权"), ("Alpha", "0.4"))
    });
    Check("图像融合输出图像", fuse.Success && fuse.Outputs.GetValueOrDefault("Image") is IImagePayload, fuse.Error);

    var sharpness = await new SharpnessNode().ExecuteAsync(ImageContext(
        "image.sharpness", source, Parameters(("Mode", "拉普拉斯方差"), ("MinScore", "1"))));
    Check("清晰度评估输出分数",
        sharpness.Success && sharpness.Outputs.GetValueOrDefault("Score") is double score && score > 0,
        sharpness.Error);
}

private static void TestRoundSixRegistration()
{
    Console.WriteLine("\n[37] 第六轮新增节点与多形状 ROI 参数");

    var registry = new AlgorithmRegistry();
    registry.ScanAssembly(typeof(ImageSourceNode).Assembly);

    foreach (var key in new[] { "image.video", "image.transform", "io.report" })
    {
        Check($"注册表包含 {key}", registry.Find(key) is not null, key);
    }

    Check("几何变换支持 ROI", registry.Find("image.transform")?.SupportsRoi == true);
    Check("视频取帧暴露取帧方式", registry.Find("image.video")?.Parameters.Any(p => p.Key == "Mode") == true);
    Check("检测报告暴露标题参数", registry.Find("io.report")?.Parameters.Any(p => p.Key == "Title") == true);

    var roiParameters = RoiSupport.CreateParameterDefinitions();
    Check("ROI 参数包含形状", roiParameters.Any(p => p.Key == RoiSupport.ShapeKey));
    Check("ROI 参数包含多边形顶点", roiParameters.Any(p => p.Key == RoiSupport.PointsKey));
    Check("ROI 参数包含圆心半径", roiParameters.Any(p => p.Key == RoiSupport.RadiusKey));
}

private static void TestTypedResultPorts()
{
    Console.WriteLine("\n[37b] 节点结构化结果端口");

    Check("颜色识别提供颜色对象端口",
        new ColorIdentifyNode().Descriptor.Outputs.Any(p => p.Name == "ColorData" && p.DataType == "ColorData"));
    Check("Blob 分析提供 Blob 对象端口",
        new BlobAnalysisNode().Descriptor.Outputs.Any(p => p.Name == "BlobData" && p.DataType == "BlobData"));
    Check("字符识别提供文本对象端口",
        new OcrNode().Descriptor.Outputs.Any(p => p.Name == "TextData" && p.DataType == "TextData"));

    var color = new ColorData { Hex = "#112233", B = 51, G = 34, R = 17, Brightness = 30, Region = "Target", Area = 100 };
    Check("颜色对象可展开为指标", color.ToMetrics()["R"] == 17 && color.ToMetrics()["Area"] == 100);

    var blob = new BlobData
    {
        Count = 2,
        TotalArea = 50,
        MaxArea = 30,
        Passed = true,
        Items = new[] { new BlobItemData { X = 1, Y = 2, Area = 30 }, new BlobItemData { X = 4, Y = 5, Area = 20 } }
    };
    Check("Blob 对象包含明细", blob.Count == 2 && blob.Items.Count == 2 && blob.ToMetrics()["Passed"] == 1);

    var text = new TextData
    {
        Text = "ABC-123",
        Score = 0.9,
        RegionCount = 1,
        Passed = true,
        Regions = new[] { new TextRegionData { X = 0, Y = 0, Width = 40, Height = 12, Text = "ABC-123", Score = 0.9 } }
    };
    Check("文本对象包含区域明细", text.ToMetrics()["TextLength"] == 7 && text.Regions[0].Text == "ABC-123");
}

private static Task TestMultiShapeRoi()
{
    Console.WriteLine("\n[38] 矩形 / 多边形 / 圆形 ROI 裁剪与掩膜");

    using var source = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(255));

    var rectParameters = Parameters(
        ("RoiEnabled", "true"), ("RoiShape", "矩形"),
        ("RoiX", "10"), ("RoiY", "20"), ("RoiWidth", "30"), ("RoiHeight", "40"));
    using (var rect = RoiSupport.Apply(rectParameters, source))
    {
        Check("矩形 ROI 尺寸正确", rect.Image.Width == 30 && rect.Image.Height == 40,
            $"{rect.Image.Width}x{rect.Image.Height}");
        Check("矩形 ROI 形状标记正确", rect.Shape == RoiShape.Rectangle);
        Check("矩形 ROI 覆盖率为 1", Math.Abs(rect.Coverage - 1) < 1e-6, rect.Coverage.ToString("0.###"));
    }

    var polygonParameters = Parameters(
        ("RoiEnabled", "true"), ("RoiShape", "多边形"),
        ("RoiPoints", "10,10;90,10;50,90"),
        ("RoiX", "10"), ("RoiY", "10"), ("RoiWidth", "80"), ("RoiHeight", "80"));
    using (var polygon = RoiSupport.Apply(polygonParameters, source))
    {
        Check("多边形 ROI 包围盒正确", polygon.Rect.Width == 80 && polygon.Rect.Height == 80,
            $"{polygon.Rect}");
        Check("多边形 ROI 形状标记正确", polygon.Shape == RoiShape.Polygon);
        Check("多边形 ROI 覆盖率接近 0.5", polygon.Coverage is > 0.45 and < 0.55,
            polygon.Coverage.ToString("0.###"));
        Check("多边形外部被置零", polygon.Image.At<byte>(79, 0) == 0, polygon.Image.At<byte>(79, 0).ToString());
        Check("多边形内部保留原值", polygon.Image.At<byte>(40, 40) > 0, polygon.Image.At<byte>(40, 40).ToString());
    }

    var circleParameters = Parameters(
        ("RoiEnabled", "true"), ("RoiShape", "圆形"),
        ("RoiCenterX", "50"), ("RoiCenterY", "50"), ("RoiRadius", "20"),
        ("RoiX", "30"), ("RoiY", "30"), ("RoiWidth", "41"), ("RoiHeight", "41"));
    using (var circle = RoiSupport.Apply(circleParameters, source))
    {
        Check("圆形 ROI 包围盒正确", circle.Rect.Width == 41 && circle.Rect.Height == 41,
            $"{circle.Rect}");
        Check("圆形 ROI 形状标记正确", circle.Shape == RoiShape.Circle);
        Check("圆形 ROI 覆盖率接近 π/4", Math.Abs(circle.Coverage - Math.PI / 4) < 0.05,
            circle.Coverage.ToString("0.###"));
        Check("圆形外部被置零", circle.Image.At<byte>(0, 0) == 0, circle.Image.At<byte>(0, 0).ToString());
        Check("圆心保留原值", circle.Image.At<byte>(20, 20) > 0, circle.Image.At<byte>(20, 20).ToString());
    }

    return Task.CompletedTask;
}

private static async Task TestTransformAndReport()
{
    Console.WriteLine("\n[39] 几何变换 / 视频取帧 / 检测报告");

    using var input = new Mat(60, 100, MatType.CV_8UC3, Scalar.All(200));

    var scale = await new ImageTransformNode().ExecuteAsync(ImageContext(
        "image.transform", input,
        Parameters(("TransformMode", "缩放"), ("ScaleX", "0.5"), ("ScaleY", "0.5"))));
    Check("缩放输出尺寸正确",
        scale.Success && scale.Outputs.GetValueOrDefault("Image") is IImagePayload scaled
        && scaled.Width == 50 && scaled.Height == 30,
        scale.Error);

    var mirror = await new ImageTransformNode().ExecuteAsync(ImageContext(
        "image.transform", input,
        Parameters(("TransformMode", "镜像"), ("FlipMode", "水平"))));
    Check("镜像保持原尺寸",
        mirror.Success && mirror.Outputs.GetValueOrDefault("Image") is IImagePayload flipped
        && flipped.Width == 100 && flipped.Height == 60,
        mirror.Error);

    var missingVideo = await new VideoSourceNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "video-run",
        Node = new NodeDefinition { Name = "视频取帧", TypeKey = "image.video" },
        Parameters = Parameters(("VideoPath", Path.Combine(Path.GetTempPath(), "visionflow_missing.mp4"))),
        SharedState = new ConcurrentDictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
    });
    Check("视频缺失时返回失败", !missingVideo.Success && missingVideo.Error?.Contains("视频不存在") == true,
        missingVideo.Error);

    var shared = new ConcurrentDictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
    {
        [RunSharedKeys.WorkflowName] = "冒烟流程"
    };
    var snapshots = new ConcurrentDictionary<string, NodeOutputSnapshot>(StringComparer.OrdinalIgnoreCase)
    {
        ["match"] = new NodeOutputSnapshot
        {
            NodeId = "match",
            NodeName = "模板匹配",
            Outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Score"] = 0.98
            }
        }
    };
    shared[RunSharedKeys.NodeOutputs] = snapshots;

    var report = await new ReportNode().ExecuteAsync(new NodeExecutionContext
    {
        RunId = "report-run",
        Node = new NodeDefinition { Name = "检测报告", TypeKey = "io.report" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Image"] = Wrap(input.Clone()),
            ["Result"] = 1d
        },
        Parameters = Parameters(
            ("Folder", Path.Combine(Path.GetTempPath(), "VisionFlow", "tests")),
            ("FileName", "smoke_{timestamp}"),
            ("Title", "冒烟检测报告")),
        SharedState = shared
    });

    Check("检测报告生成成功", report.Success, report.Error);
    var reportPath = report.Outputs.GetValueOrDefault("Path") as string;
    Check("报告文件存在", !string.IsNullOrWhiteSpace(reportPath) && File.Exists(reportPath), reportPath);
    if (!string.IsNullOrWhiteSpace(reportPath) && File.Exists(reportPath))
    {
        var html = File.ReadAllText(reportPath);
        Check("报告包含标题", html.Contains("冒烟检测报告", StringComparison.Ordinal));
        Check("报告包含模块输出", html.Contains("模板匹配.Score", StringComparison.Ordinal));
        Check("报告包含结果图", html.Contains("data:image/png;base64,", StringComparison.Ordinal));
    }

    Check("报告判定通过",
        report.Outputs.GetValueOrDefault("Passed") is double passed && Math.Abs(passed - 1) < 1e-9,
        report.Outputs.GetValueOrDefault("Passed")?.ToString());
}

private static OpenCvImagePayload Wrap(Mat image) => new(image);

private static NodeExecutionContext ImageContext(string typeKey, Mat image, NodeParameters parameters)
    => new()
    {
        RunId = "image-run",
        Node = new NodeDefinition { Name = typeKey, TypeKey = typeKey },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Image"] = image
        },
        Parameters = parameters,
        SharedState = new ConcurrentDictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
    };

private static void TestCodeHighlighting()
{
    Console.WriteLine("\n[39] 代码高亮与行号分词");

    var csharp = CSharpCodeTokenizer.Tokenize("public class Demo\n{\n  // note\n  string s = \"hi\";\n  int n = 42;\n  Console.WriteLine(s);\n}");
    Check("C# 高亮识别关键字", csharp.Any(t => t.Kind == CodeTokenKind.Keyword));
    Check("C# 高亮识别注释/字符串/数字",
        csharp.Any(t => t.Kind == CodeTokenKind.Comment)
        && csharp.Any(t => t.Kind == CodeTokenKind.String)
        && csharp.Any(t => t.Kind == CodeTokenKind.Number));
    Check("C# 高亮识别类型与方法",
        csharp.Any(t => t.Kind == CodeTokenKind.Type)
        && csharp.Any(t => t.Kind == CodeTokenKind.Method));

    var python = PythonCodeTokenizer.Tokenize("def f(a):\n    # note\n    print(\"hi\", 42)\n    return a");
    Check("Python 高亮识别关键字", python.Any(t => t.Kind == CodeTokenKind.Keyword));
    Check("Python 高亮识别注释/字符串/数字",
        python.Any(t => t.Kind == CodeTokenKind.Comment)
        && python.Any(t => t.Kind == CodeTokenKind.String)
        && python.Any(t => t.Kind == CodeTokenKind.Number));
}

private static void TestPointAndStructuredResults()
{
    Console.WriteLine("\n[40] Point 组合与结构化结果");

    var point = PointData.Parse("12.5,7.5");
    Check("Point 可从文本解析", point is not null && Math.Abs(point.X - 12.5) < 1e-9 && Math.Abs(point.Y - 7.5) < 1e-9);

    var objects = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = new PointData(0, 0),
        ["B"] = new PointData(3, 4)
    };
    var distance = ExpressionEvaluator.Evaluate("Distance(A,B)", new Dictionary<string, double>(), objects);
    Check("公式可直接计算两点距离", Math.Abs(distance - 5) < 1e-9, distance.ToString("0.###"));

    var alias = ExpressionEvaluator.Evaluate("A.x + B.y", new Dictionary<string, double>(), objects);
    Check("公式可读取点的 x/y", Math.Abs(alias - 4) < 1e-9, alias.ToString("0.###"));

    var descriptor = new NodeTypeDescriptor
    {
        TypeKey = "test.structured",
        DisplayName = "结构化测试",
        Category = "定位",
        Outputs = new List<PortDefinition>
        {
            new("Score", "分数", "Number"),
            new("X", "X", "Number"),
            new("Y", "Y", "Number")
        }
    };
    VisionResultPorts.Decorate(descriptor);

    Check("节点自动增加结构化结果端口",
        descriptor.Outputs.Any(p => p.Name == "Result" && p.DataType == "VisionResult"));
    Check("标量端口在画布上折叠",
        descriptor.Outputs.Where(p => p.Name is "Score" or "X" or "Y").All(p => p.Hidden));

    var result = NodeResult.Ok(
        new Dictionary<string, object?>
        {
            ["Score"] = 0.92,
            ["X"] = 120d,
            ["Y"] = 80d
        },
        null,
        new Dictionary<string, double> { ["Score"] = 0.92, ["Passed"] = 1 });
    var data = VisionResultData.Create(
        new NodeDefinition { Name = "测试", TypeKey = "test.structured" },
        result);
    Check("结构化结果聚合坐标/分数/合格", Math.Abs(data.X - 120) < 1e-9
                                             && Math.Abs(data.Y - 80) < 1e-9
                                             && Math.Abs(data.Score - 0.92) < 1e-9
                                             && data.Passed);
}

private static async Task TestContourFeatureLearning()
{
    Console.WriteLine("\n[41] 轮廓特征点学习与掩膜");

    using var image = new Mat(80, 80, MatType.CV_8UC3, Scalar.All(0));
    Cv2.Rectangle(image, new Rect(10, 10, 60, 50), new Scalar(255, 255, 255), 2);
    Cv2.Circle(image, new Point(40, 35), 12, new Scalar(180, 180, 180), 2);

    var options = new ContourLearnOptions
    {
        Automatic = false,
        ContrastThreshold = 60,
        MinChainLength = 8,
        Spacing = 3,
        MaxFeatures = 60
    };

    var template = ContourTemplateLearner.Learn(image, new Rect(0, 0, 80, 80), options);
    Check("学习到轮廓特征点", template.Points.Count > 0, template.Points.Count.ToString());
    Check("特征点记录梯度方向",
        template.Points.All(p => Math.Abs(Math.Sqrt(p.DX * p.DX + p.DY * p.DY) - 1) < 0.05));

    using var annotated = ContourTemplateLearner.Draw(image, new Rect(0, 0, 80, 80), template);
    Check("学习结果可绘制预览", !annotated.Empty() && annotated.Width == 80);

    var score = ContourTemplateLearner.ScoreFeatures(image, template, 0, 1, new Point2d(40, 40));
    Check("同一位置特征评分有效", score > 0.2, score.ToString("0.###"));

    var masked = new ContourLearnOptions
    {
        Automatic = false,
        ContrastThreshold = 60,
        MinChainLength = 8,
        Spacing = 3,
        MaxFeatures = 60,
        Masks = new List<MaskRegion>
        {
            new() { Type = "rect", X = 0, Y = 0, Width = 80, Height = 80 }
        }
    };
    var maskedTemplate = ContourTemplateLearner.Learn(image, new Rect(0, 0, 80, 80), masked);
    Check("掩膜可屏蔽全部特征", maskedTemplate.Points.Count == 0, maskedTemplate.Points.Count.ToString());

    await Task.CompletedTask;
}

private static void TestMultiPointCalibration()
{
    Console.WriteLine("\n[42] 九点/十二点标定与纠偏");

    static CalibrationPair Pair(double x, double y, double angle = double.NaN)
        => new(x, y,
            2 * x + 0.5 * y + 10,
            -0.3 * x + 1.5 * y + 5,
            double.IsNaN(angle) ? null : angle);

    var nine = new List<CalibrationPair>
    {
        Pair(0, 0), Pair(50, 0), Pair(100, 0),
        Pair(0, 50), Pair(50, 50), Pair(100, 50),
        Pair(0, 100), Pair(50, 100), Pair(100, 100)
    };

    var matrix = CalibrationMatrix.SolveAffine(nine);
    Check("九点标定可解算矩阵", matrix is not null);
    if (matrix is not null)
    {
        var mapped = matrix.Map(25, 30);
        Check("标定矩阵映射正确",
            Math.Abs(mapped.X - 75) < 1e-6 && Math.Abs(mapped.Y - 42.5) < 1e-6,
            $"{mapped.X:0.###},{mapped.Y:0.###}");
        Check("标定残差接近零", matrix.ComputeRmse(nine) < 1e-6, matrix.ComputeRmse(nine).ToString("0.######"));

        var roundTrip = CalibrationMatrix.FromJson(matrix.ToJson());
        Check("标定矩阵 JSON 往返",
            roundTrip is not null && Math.Abs(roundTrip.M11 - 2) < 1e-9 && Math.Abs(roundTrip.M21 + 0.3) < 1e-9);
    }

    var twelve = new List<CalibrationPair>(nine)
    {
        Pair(50, 50, 0), Pair(50, 50, 90), Pair(50, 50, 180)
    };
    var twelveNode = new MultiPointCalibrationNode();
    var result = twelveNode.ExecuteAsync(new NodeExecutionContext
    {
        RunId = "calibration-twelve",
        Node = new NodeDefinition { Name = "十二点标定", TypeKey = "vision.multipointcalibration" },
        Parameters = Parameters(
            ("Mode", "十二点"),
            ("Pairs", CalibrationMatrix.FormatPairs(twelve)),
            ("SaveMatrix", "false"),
            ("MaxRmse", "1"),
            ("Draw", "false"))
    }).GetAwaiter().GetResult();

    Check("十二点标定节点执行成功", result.Success, result.Error);
    if (result.Success && matrix is not null)
    {
        var correction = new CalibrationCorrectionNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "calibration-correction",
            Node = new NodeDefinition { Name = "标定纠偏", TypeKey = "vision.calibrationcorrection" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Matrix"] = matrix.ToJson(),
                ["Point"] = new PointData(110, 100)
            },
            Parameters = Parameters(
                ("UseMatrix", "true"),
                ("ReferenceX", "100"),
                ("ReferenceY", "100"),
                ("Tolerance", "100"),
                ("Draw", "false"))
        }).GetAwaiter().GetResult();

        Check("标定纠偏节点执行成功", correction.Success, correction.Error);
        var dx = correction.Outputs.GetValueOrDefault("DX") as double?;
        var dy = correction.Outputs.GetValueOrDefault("DY") as double?;
        Check("纠偏值按矩阵换算到工位",
            dx.HasValue && Math.Abs(dx.Value - 20) < 1e-6
            && dy.HasValue && Math.Abs(dy.Value + 3) < 1e-6,
            $"{dx},{dy}");
    }
}

private static void TestResourceMonitoring()
{
    Console.WriteLine("\n[43] 系统资源与 GC 监控");

    var monitor = new SystemResourceMonitor();
    var first = monitor.Sample();
    Thread.Sleep(150);
    var second = monitor.Sample();

    Check("采样包含 CPU 信息", second.SystemCpuPercent is >= 0 and <= 100);
    Check("采样包含内存信息", second.SystemMemoryTotalMb > 0 && second.SystemMemoryUsedMb >= 0,
        $"{second.SystemMemoryUsedMb:0}/{second.SystemMemoryTotalMb:0}");
    Check("采样包含磁盘信息", second.DiskTotalGb > 0, second.DiskText);
    Check("历史采样有上限且递增", monitor.History.Count >= 2 && monitor.Latest is not null);

    monitor.ResetBaseline();
    var trend = monitor.AnalyzeTrend();
    Check("可分析托管内存趋势", trend.ElapsedSeconds >= 0 && !string.IsNullOrWhiteSpace(trend.Summary));

    var cache = new WeakReferenceCache<string, byte[]>(4);
    var buffer = cache.GetOrAdd("a", _ => new byte[1024]);
    Check("弱引用缓存可存取", buffer.Length == 1024 && cache.TryGet("a", out var cached) && cached is not null);
    cache.Clear();
    Check("弱引用缓存可清空", cache.Count == 0 && !cache.TryGet("a", out _));
}

    private static async Task TestRoundTenDataAndRoi()
    {
        Console.WriteLine("\n[45] 数据转换、脚本动态访问与 ROI 跟随");

        var registry = new AlgorithmRegistry();
        registry.ScanAssembly(typeof(ImageSourceNode).Assembly);
        Check("数据转换节点已注册", registry.Find("data.convert")?.Category == "数据");
        var roiParameters = RoiSupport.CreateParameterDefinitions();
        Check("跟随位置修正由 ROI 绘制界面配置，属性中无重复来源选项",
            roiParameters.All(p => p.Key != RoiSupport.InheritPoseKey
                && p.Key != "RoiSource" && p.Key != "RoiSourceNode"));

        var convert = new DataConvertNode();

        var textResult = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-text",
            Node = new NodeDefinition { Name = "转文本", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = 12.5 },
            Parameters = Parameters(("TargetType", DataConvertNode.TextType), ("Digits", "1"))
        });
        Check("数值转换为文本",
            textResult.Success && textResult.Outputs["Value"] as string == "12.5",
            textResult.Error ?? textResult.Outputs.GetValueOrDefault("Value")?.ToString());

        var pointResult = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-point",
            Node = new NodeDefinition { Name = "转点位", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = "7,8" },
            Parameters = Parameters(("TargetType", DataConvertNode.PointType))
        });
        Check("文本转换为点位",
            pointResult.Success
            && pointResult.Outputs["Value"] is PointData point
            && Math.Abs(point.X - 7) < 1e-9
            && Math.Abs(point.Y - 8) < 1e-9,
            pointResult.Error ?? pointResult.Outputs.GetValueOrDefault("Value")?.ToString());

        var aggregateResult = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-aggregate",
            Node = new NodeDefinition { Name = "转整体类", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Input"] = 1.5,
                ["B"] = new PointData(2, 3)
            },
            Parameters = Parameters(("TargetType", DataConvertNode.AggregateType))
        });
        Check("多输入打包为结构化整体类",
            aggregateResult.Success
            && aggregateResult.Outputs["Value"] is AggregateData aggregate
            && aggregate.Values.Count == 2
            && aggregate.Values["B"] is PointData,
            aggregateResult.Error);

        var visionResult = new VisionResultData
        {
            Score = 0.87,
            Center = new PointData(15, 25),
            Roi = new ResultRect(10, 20, 20, 10)
        };
        var scoreResult = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-score",
            Node = new NodeDefinition { Name = "提取得分", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = visionResult },
            Parameters = Parameters(("TargetType", DataConvertNode.ScoreType))
        });
        Check("VisionResult 提取得分为内部数值",
            scoreResult.Success && scoreResult.Outputs["Value"] is double score && Math.Abs(score - 0.87) < 1e-9,
            scoreResult.Error ?? scoreResult.Outputs.GetValueOrDefault("Value")?.ToString());

        var centerResult = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-roi-center",
            Node = new NodeDefinition { Name = "提取 ROI 中心", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = visionResult },
            Parameters = Parameters(("TargetType", DataConvertNode.RoiCenterType))
        });
        Check("VisionResult 提取 ROI 中心点",
            centerResult.Success
            && centerResult.Outputs["Value"] is PointData center
            && Math.Abs(center.X - 20) < 1e-9
            && Math.Abs(center.Y - 25) < 1e-9,
            centerResult.Error ?? centerResult.Outputs.GetValueOrDefault("Value")?.ToString());

        var centerXResult = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-center-x",
            Node = new NodeDefinition { Name = "提取中心 X", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = visionResult },
            Parameters = Parameters(("TargetType", DataConvertNode.CenterXType))
        });
        var centerYResult = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-center-y",
            Node = new NodeDefinition { Name = "提取中心 Y", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = visionResult },
            Parameters = Parameters(("TargetType", DataConvertNode.CenterYType))
        });
        Check("VisionResult 中心 X/Y 可分别转换为数值",
            centerXResult.Success && centerXResult.Outputs["Value"] is double centerX && Math.Abs(centerX - 20) < 1e-9
            && centerYResult.Success && centerYResult.Outputs["Value"] is double centerY && Math.Abs(centerY - 25) < 1e-9,
            $"{centerXResult.Error ?? centerXResult.Outputs.GetValueOrDefault("Value")?.ToString()}; "
            + $"{centerYResult.Error ?? centerYResult.Outputs.GetValueOrDefault("Value")?.ToString()}");

        var scriptCompiled = ScriptCompiler.Compile(
            "var value = ctx.GetInput(\"Value\");\nctx.SetOutput(\"X\", value.X);\nctx.SetOutput(\"Y\", value.Y);\nreturn value;",
            string.Empty);
        Check("脚本 dynamic 编译成功", scriptCompiled.Success, scriptCompiled.Error);
        if (scriptCompiled.Success)
        {
            var scriptContext = new ScriptContext
            {
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Value"] = new PointData(5, 6)
                }
            };
            var returned = scriptCompiled.Runner!(scriptContext);
            Check("脚本可直接访问 dynamic 对象属性",
                scriptContext.Outputs["X"] is double x && Math.Abs(x - 5) < 1e-9
                && scriptContext.Outputs["Y"] is double y && Math.Abs(y - 6) < 1e-9
                && returned is PointData,
                returned?.GetType().Name);
        }

    }

    private static async Task TestRoundElevenTemplatesAndConversion()
    {
        Console.WriteLine("\n[46] 模板节点一致性、ROI 跟随与内部类型转换");

        var registry = new AlgorithmRegistry();
        registry.ScanAssembly(typeof(ImageSourceNode).Assembly);

        foreach (var key in new[]
                 {
                     "vision.contourtemplate", "vision.template", "vision.presence",
                     "vision.anomaly", "vision.count"
                 })
        {
            var type = registry.Find(key);
            Check($"{key} 统一提供多模板学习参数",
                type?.SupportsTemplate == true
                && type.Parameters.Any(p => p.Key == "MatchMode")
                && type.Parameters.Any(p => p.Key == "TemplateGroup"),
                type is null ? "未注册" : string.Join(",", type.Parameters.Select(p => p.Key)));
        }

        var target = registry.Find("data.convert")?.Parameters.FirstOrDefault(p => p.Key == "TargetType");
        Check("数据转换目标类型不再包含 JSON",
            target is not null && target.Options.All(option => !option.Contains("JSON", StringComparison.OrdinalIgnoreCase)),
            target is null ? "缺少 TargetType" : string.Join("/", target.Options));
        Check("数据转换可直接提取得分与 ROI 中心",
            target is not null
            && target.Options.Contains(DataConvertNode.ScoreType)
            && target.Options.Contains(DataConvertNode.RoiCenterType)
            && target.Options.Contains(DataConvertNode.CenterXType)
            && target.Options.Contains(DataConvertNode.CenterYType),
            target is null ? "缺少 TargetType" : string.Join("/", target.Options));

        var convert = new DataConvertNode();
        var geometry = GeometryData.Circle(30, 40, 15);

        var geometryPoint = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-geometry-point",
            Node = new NodeDefinition { Name = "几何转点位", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = geometry },
            Parameters = Parameters(("TargetType", DataConvertNode.PointType))
        });
        Check("几何转换为点位",
            geometryPoint.Success
            && geometryPoint.Outputs["Value"] is PointData geometryCenter
            && Math.Abs(geometryCenter.X - 30) < 1e-9
            && Math.Abs(geometryCenter.Y - 40) < 1e-9,
            geometryPoint.Error ?? geometryPoint.Outputs.GetValueOrDefault("Value")?.ToString());

        var geometryNumber = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-geometry-number",
            Node = new NodeDefinition { Name = "几何转数值", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = geometry },
            Parameters = Parameters(("TargetType", DataConvertNode.NumberType))
        });
        Check("几何转换为数值",
            geometryNumber.Success
            && geometryNumber.Outputs["Value"] is double geometryX
            && Math.Abs(geometryX - 30) < 1e-9,
            geometryNumber.Error ?? geometryNumber.Outputs.GetValueOrDefault("Value")?.ToString());

        var roiParameters = Parameters(
            ("RoiEnabled", "true"),
            ("RoiX", "40"), ("RoiY", "40"),
            ("RoiWidth", "20"), ("RoiHeight", "20"));
        var fixedParameters = Parameters(
            ("RoiEnabled", "true"),
            ("RoiX", "40"), ("RoiY", "40"),
            ("RoiWidth", "20"), ("RoiHeight", "20"),
            ("RoiInheritPose", "false"));

        using var source = new Mat(100, 200, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(source, new Rect(45, 45, 10, 10), Scalar.All(255), -1);

        using var followed = RoiSupport.Apply(roiParameters, source, new PoseOffset { DeltaX = 20, DeltaY = 10 });
        Check("ROI 跟随位置修正按绘制中心平移",
            followed.Rect == new Rect(60, 50, 20, 20), followed.Rect.ToString());

        using var fixedRoi = RoiSupport.Apply(fixedParameters, source, new PoseOffset { DeltaX = 20, DeltaY = 10 });
        Check("关闭跟随位置修正时 ROI 保持原位",
            fixedRoi.Rect == new Rect(40, 40, 20, 20), fixedRoi.Rect.ToString());

        var referenced = new PoseOffset { DeltaX = 3, DeltaY = 4 }.WithReference(50, 60);
        Check("跟随位姿以绘制 ROI 中心为参考",
            Math.Abs(referenced.ReferenceX - 50) < 1e-9
            && Math.Abs(referenced.ReferenceY - 60) < 1e-9
            && Math.Abs(referenced.DeltaX - 3) < 1e-9,
            $"{referenced.ReferenceX},{referenced.ReferenceY}");
    }

private static async Task TestRoundTwelveAggregateCalibrationAndMerge()
    {
        Console.WriteLine("\n[47] 结构化整体类、循环合并与标定参数内移");

        var registry = new AlgorithmRegistry();
        registry.ScanAssembly(typeof(ImageSourceNode).Assembly);

        Check("视觉节点统一输出 VisionResult 端口",
            string.Equals(registry.Find("vision.contourtemplate")?.FindOutput("Result")?.DataType, "VisionResult",
                StringComparison.OrdinalIgnoreCase));

        var loopType = registry.Find("logic.loop");
        Check("循环节点合并为循环 / 子流程双模式",
            loopType?.SupportsSubWorkflow == true
            && loopType.Parameters.Any(p => p.Key == "Mode" && p.Options.Contains("子流程")),
            loopType is null ? "未注册" : string.Join("/", loopType.Parameters.Select(p => p.Key)));

        var loopHidden = loopType?.Parameters.Where(p => p.Hidden).Select(p => p.Key).ToList() ?? new List<string>();
        Check("循环运行时参数从属性面板隐藏",
            new[] { "Index", "Total", "Iterations" }.All(loopHidden.Contains),
            string.Join(",", loopHidden));

        var oldSubflow = registry.Find("logic.subflow");
        Check("旧子流程类型保留兼容但工具箱隐藏",
            oldSubflow is not null && oldSubflow.Hidden,
            oldSubflow is null ? "未注册" : $"Hidden={oldSubflow.Hidden}");

        var loopNode = new NodeDefinition { Name = "子流程", TypeKey = "logic.loop" };
        loopNode.Parameters["Mode"] = "子流程";
        var loopResult = await new LoopNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "loop-subflow-mode",
            Node = loopNode,
            Parameters = Parameters(("Mode", LoopNode.SubflowMode), ("Count", "4"))
        });
        Check("子流程模式整体只执行一次",
            loopResult.Success
            && loopResult.Outputs["Total"] is double total && Math.Abs(total - 1) < 1e-9
            && loopResult.Outputs["Status"] is string loopStatus && loopStatus.Contains("子流程"),
            loopResult.Error ?? loopResult.Outputs.GetValueOrDefault("Status")?.ToString());

        var convertType = registry.Find("data.convert");
        Check("数据转换声明 Result1~Result6 输出",
            new[] { "Result1", "Result2", "Result3", "Result4", "Result5", "Result6" }
                .All(key => convertType?.FindOutput(key) is not null));

        var first = new VisionResultData
        {
            Kind = "vision.contourtemplate",
            Label = "匹配 A",
            Center = new PointData(1, 2),
            Score = 0.86
        };
        var second = new VisionResultData
        {
            Kind = "vision.presence",
            Label = "有无 B",
            Center = new PointData(3, 4),
            Passed = true
        };

        var aggregate = await new DataConvertNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-aggregate",
            Node = new NodeDefinition { Name = "结构化整体类", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Input"] = first,
                ["B"] = second
            },
            Parameters = Parameters(("TargetType", DataConvertNode.AggregateType))
        });
        Check("结构化整体类按槽位拆出单个结果",
            aggregate.Success
            && ReferenceEquals(aggregate.Outputs["Result1"], first)
            && ReferenceEquals(aggregate.Outputs["Result2"], second)
            && aggregate.Outputs["Result3"] is null
            && aggregate.Outputs["Result6"] is null,
            aggregate.Error);

        var calibrationType = registry.Find("vision.multipointcalibration");
        var calibrationParameters = calibrationType?.Parameters ?? new List<ParameterDefinition>();
        Check("多点标定参数全部移入双击窗口",
            calibrationParameters.Count >= 10 && calibrationParameters.All(p => p.Hidden),
            string.Join(",", calibrationParameters.Where(p => !p.Hidden).Select(p => p.Key)));

        Check("标定模式决定 9 / 12 组采集目标",
            MultiPointCalibrationNode.ExpectedCount("九点") == 9
            && MultiPointCalibrationNode.ExpectedCount("十二点") == 12);
        Check("自动采集默认提供 9 个工位点",
            MultiPointCalibrationNode.DefaultTargetsText
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length == 9);

        var autoNode = new NodeDefinition { Name = "自动标定", TypeKey = "vision.multipointcalibration" };
        autoNode.Parameters[MultiPointCalibrationNode.TargetsKey] = MultiPointCalibrationNode.DefaultTargetsText;
        var autoCalibration = new MultiPointCalibrationNode();
        var firstPoint = new VisionResultData
        {
            Kind = "vision.contourtemplate",
            Center = new PointData(10, 20),
            Angle = 5
        };

        var pending = await autoCalibration.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "auto-calibration-1",
            Node = autoNode,
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Points"] = firstPoint },
            Parameters = Parameters(
                (MultiPointCalibrationNode.ModeKey, "九点"),
                (MultiPointCalibrationNode.AutoCaptureKey, "true"),
                (MultiPointCalibrationNode.SaveMatrixKey, "false"))
        });
        Check("自动采集首次运行只累计一组",
            pending.Success
            && pending.Outputs["PointCount"] is double captured && Math.Abs(captured - 1) < 1e-9
            && pending.Outputs["Status"] is string pendingStatus && pendingStatus.Contains("1/9"),
            pending.Error ?? pending.Outputs.GetValueOrDefault("Status")?.ToString());
        Check("采集结果写回节点参数供下次累计",
            autoNode.Parameters.TryGetValue(MultiPointCalibrationNode.SamplesKey, out var samples)
            && samples.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length == 1,
            autoNode.Parameters.GetValueOrDefault(MultiPointCalibrationNode.SamplesKey));

        var existingSamples = string.Join("\n",
            "0,0", "100,0", "200,0", "0,100", "100,100", "200,100", "0,200", "100,200");
        autoNode.Parameters[MultiPointCalibrationNode.SamplesKey] = existingSamples;
        var lastPoint = new VisionResultData
        {
            Kind = "vision.contourtemplate",
            Center = new PointData(200, 200)
        };
        var completed = await autoCalibration.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "auto-calibration-9",
            Node = autoNode,
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Points"] = lastPoint },
            Parameters = Parameters(
                (MultiPointCalibrationNode.ModeKey, "九点"),
                (MultiPointCalibrationNode.AutoCaptureKey, "true"),
                (MultiPointCalibrationNode.SaveMatrixKey, "false"),
                (MultiPointCalibrationNode.MaxRmseKey, "1"),
                (MultiPointCalibrationNode.TargetsKey, MultiPointCalibrationNode.DefaultTargetsText),
                (MultiPointCalibrationNode.SamplesKey, existingSamples))
        });
        Check("累计 9 组后自动解算标定矩阵",
            completed.Success
            && completed.Outputs["Matrix"] is string matrixJson && matrixJson.Length > 10
            && completed.Outputs["PointCount"] is int used && used == 9
            && completed.Outputs["Passed"] is double calibrationPassed && calibrationPassed > 0
            && completed.Outputs["Status"] is string completedStatus && completedStatus.Contains("自动采集"),
            completed.Error ?? completed.Outputs.GetValueOrDefault("Status")?.ToString());
    }

    private static async Task TestRoundThirteenPoseType()
    {
        Console.WriteLine("\n[Round13] 位姿类型贯通与节点数据类型");

        var convert = new DataConvertNode();
        var vision = new VisionResultData
        {
            Center = new PointData(30, 40),
            Angle = 12.5,
            Scale = 1.02
        };

        var fromVision = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-pose-vision",
            Node = new NodeDefinition { Name = "转位姿", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = vision },
            Parameters = Parameters(("TargetType", DataConvertNode.PoseType))
        });
        Check("VisionResult 转换为位姿",
            fromVision.Success
            && fromVision.Outputs["Value"] is PoseData visionPose
            && Math.Abs(visionPose.X - 30) < 1e-9
            && Math.Abs(visionPose.Y - 40) < 1e-9
            && Math.Abs(visionPose.Angle - 12.5) < 1e-9,
            fromVision.Error ?? fromVision.Outputs.GetValueOrDefault("Value")?.ToString());

        var fromText = await convert.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "convert-pose-text",
            Node = new NodeDefinition { Name = "文本转位姿", TypeKey = "data.convert" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Input"] = "5,6,90,1.5" },
            Parameters = Parameters(("TargetType", DataConvertNode.PoseType))
        });
        Check("文本 x,y,angle,scale 转换为位姿",
            fromText.Success
            && fromText.Outputs["Value"] is PoseData textPose
            && Math.Abs(textPose.X - 5) < 1e-9
            && Math.Abs(textPose.Y - 6) < 1e-9
            && Math.Abs(textPose.Angle - 90) < 1e-9
            && Math.Abs(textPose.Scale - 1.5) < 1e-9,
            fromText.Error ?? fromText.Outputs.GetValueOrDefault("Value")?.ToString());

        Check("Pose 属于结构化结果类型", VisionResultPorts.IsStructured("Pose"));
        Check("Pose 类型描述包含位置与角度",
            new PoseData(1, 2, 45, 1).ToString().Contains("位姿"));

        var correction = new PositionCorrectionNode();
        var corrected = await correction.ExecuteAsync(new NodeExecutionContext
        {
            RunId = "position-correction-pose",
            Node = new NodeDefinition { Name = "位置修正", TypeKey = "vision.positioncorrection" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Pose"] = new PoseData(3, 4, 15, 1)
            },
            Parameters = Parameters(("Enabled", "true"))
        });
        Check("位置修正输出位姿对象",
            corrected.Success
            && corrected.Outputs["Pose"] is PoseData correctedPose
            && Math.Abs(correctedPose.X - 3) < 1e-9
            && Math.Abs(correctedPose.Y - 4) < 1e-9
            && Math.Abs(correctedPose.Angle - 15) < 1e-9,
            corrected.Error ?? corrected.Outputs.GetValueOrDefault("Pose")?.ToString());

        Check("位置修正的位姿端口声明为 Pose 类型",
            correction.Descriptor.Outputs.Any(p => p.Name == "Pose" && p.DataType == "Pose"));

        var handEye = new HandEyeCalibrationNode();
        Check("手眼标定提供机器人位姿端口",
            handEye.Descriptor.Outputs.Any(p => p.Name == "Pose" && p.DataType == "Pose"));

        Check("数据转换目标类型包含位姿",
            convert.Descriptor.Parameters
                .Single(p => p.Key == "TargetType")
                .Options
                .Contains(DataConvertNode.PoseType));

        var pythonVersion = PythonRuntime.Version ?? string.Empty;
        Check("Python 解释器优先使用 3.13",
            pythonVersion.Contains("3.13"),
            $"{pythonVersion} @ {PythonRuntime.DefaultInterpreter}");
    }

    private static async Task TestRoundFourteenDepth3D()
    {
        Console.WriteLine("\n[Round14] 3D 深度图与深度融合图");

        var registry = new AlgorithmRegistry();
        registry.ScanAssembly(typeof(DepthImageNode).Assembly);
        var descriptor = registry.Find("image.depth");
        Check("注册表包含 3D 深度图节点", descriptor is not null, "image.depth");
        Check("深度图节点标记支持 3D 查看器", descriptor?.Supports3DViewer == true);
        Check("深度图节点输出深度与图像端口",
            descriptor?.Outputs.Any(o => o.Name == "Depth" && o.DataType == "Depth") == true
            && descriptor?.Outputs.Any(o => o.Name == "Image") == true);
        Check("深度图节点属于采集分类", descriptor?.Category == "采集", descriptor?.Category);

        const int width = 32;
        const int height = 24;
        const int datum = 32768;
        var data = new ushort[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // 中间一行做成台阶，其余保持基准，便于验证统计与分割。
                data[y * width + x] = (ushort)(datum + (y == height / 2 ? 400 : 0));
            }
        }

        var depth = new DepthSnapshot(data, width, height, 0.05, 0.05, 0.005, datum);
        Check("深度载荷报告尺寸", depth.Width == width && depth.Height == height);
        Check("深度载荷按基准换算物理高度",
            Math.Abs(depth.GetHeightMillimeters(0, height / 2) - 2.0) < 1e-9,
            depth.GetHeightMillimeters(0, height / 2).ToString("0.####"));
        Check("深度载荷越界取值为 0", depth.GetPixel(-1, -1) == 0 && depth.GetPixel(width, 0) == 0);

        var statistics = DepthImage.GetStatistics(depth);
        Check("统计得到灰度与有效像素",
            statistics.Min == datum && statistics.Max == datum + 400 && statistics.Valid == width * height && statistics.Zero == 0,
            $"{statistics.Min}/{statistics.Max}/{statistics.Valid}/{statistics.Zero}");

        var gray = DepthImage.ToGrayBytes(depth, (ushort)statistics.Min, (ushort)statistics.Max);
        Check("灰度映射输出单通道字节", gray.Length == width * height);
        Check("最低灰度映射为 0", gray[0] == 0, gray[0].ToString());
        Check("最高灰度映射为 255", gray[(height / 2) * width] == 255, gray[(height / 2) * width].ToString());

        var pseudo = DepthImage.ToPseudoColorBytes(depth, (ushort)statistics.Min, (ushort)statistics.Max);
        Check("伪彩映射输出三通道字节", pseudo.Length == width * height * 3);

        var shaded = DepthImage.ToShadedBytes(depth, (ushort)statistics.Min, (ushort)statistics.Max);
        Check("浓淡映射输出单通道字节", shaded.Length == width * height);

        var histogram = DepthImage.CalcHistogram(depth);
        Check("直方图按 65535 级统计",
            histogram.Length == 65535
            && histogram[datum] == width * (height - 1)
            && histogram[datum + 400] == width,
            $"{histogram[datum]}/{histogram[datum + 400]}");

        var profile = DepthImage.GetRowProfile(depth, height / 2, datum);
        Check("剖面取整行相对高度", profile.Length == width && profile.All(v => Math.Abs(v - 400) < 1e-9));

        var segmented = DepthImage.SegmentMainRegion(depth, 512, 32);
        var segmentedStats = DepthImage.GetStatistics(segmented);
        Check("主区域分割保留主峰高度", segmentedStats.Max == datum + 400, segmentedStats.Max.ToString());
        Check("主区域分割保留行列尺寸", segmented.Width == width && segmented.Height == height);

        var emptyStats = DepthImage.GetStatistics(new DepthSnapshot(new ushort[width * height], width, height, 1, 1, 1, datum));
        Check("全零深度图统计不抛异常", emptyStats.Valid == 0 && emptyStats.Max == 0);

        var tempDir = Path.Combine(Path.GetTempPath(), "visionflow-depth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tifPath = Path.Combine(tempDir, "depth16.tif");
        try
        {
            using (var mat = new Mat(height, width, MatType.CV_16UC1))
            {
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        mat.Set(y, x, data[y * width + x]);
                    }
                }

                Cv2.ImWrite(tifPath, mat);
            }

            Check("写出 16 位测试 TIF", File.Exists(tifPath), tifPath);
            Check("读取 16 位 TIF 成功", DepthImage.TryLoad(tifPath, out var loaded, out var loadError) && loaded is not null, loadError);
            Check("读取结果尺寸与像素一致",
                loaded is not null
                && loaded.Width == width
                && loaded.Height == height
                && loaded.GetPixel(0, height / 2) == datum + 400);

            var node = new DepthImageNode();
            var result = await node.ExecuteAsync(new NodeExecutionContext
            {
                RunId = "depth-node-run",
                Node = new NodeDefinition { Name = "3D 深度图", TypeKey = "image.depth" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                Parameters = Parameters(
                    ("FilePath", tifPath),
                    ("XResolution", "0.05"),
                    ("YResolution", "0.05"),
                    ("ZResolution", "0.005"),
                    ("Datum", datum.ToString()),
                    ("Segmentation", "Off"),
                    ("Step", "3"),
                    ("PreviewMode", "PseudoColor"))
            });

            Check("深度图节点执行成功", result.Success, result.Error);
            Check("深度图节点输出深度载荷",
                result.Outputs.TryGetValue("Depth", out var depthOut)
                && depthOut is IDepthPayload payload
                && payload.Width == width
                && Math.Abs(payload.ZResolution - 0.005) < 1e-9
                && payload.Datum == datum,
                result.Outputs.GetValueOrDefault("Depth")?.ToString());
            Check("深度图节点输出伪彩预览", result.Outputs.GetValueOrDefault("Image") is IImagePayload);
            Check("深度图节点报告高度范围",
                result.Metrics.TryGetValue("HeightRange", out var range) && Math.Abs(range - 2.0) < 1e-6,
                result.Metrics.TryGetValue("HeightRange", out var r2) ? r2.ToString("0.####") : "缺失");
            Check("深度图统计指标齐全",
                result.Metrics.ContainsKey("ValidPixels")
                && result.Metrics.ContainsKey("MaxGray")
                && result.Metrics.ContainsKey("MeanGray"));

            var grayNode = await node.ExecuteAsync(new NodeExecutionContext
            {
                RunId = "depth-node-gray",
                Node = new NodeDefinition { Name = "3D 深度图", TypeKey = "image.depth" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                Parameters = Parameters(
                    ("FilePath", tifPath),
                    ("Datum", datum.ToString()),
                    ("Segmentation", "On"),
                    ("PreviewMode", "Shaded"))
            });
            Check("深度图节点支持分割与浓淡预览", grayNode.Success, grayNode.Error);

            var missing = await node.ExecuteAsync(new NodeExecutionContext
            {
                RunId = "depth-node-missing",
                Node = new NodeDefinition { Name = "3D 深度图", TypeKey = "image.depth" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                Parameters = Parameters()
            });
            Check("未配置路径时执行失败并给出提示",
                !missing.Success && (missing.Error?.Contains("路径") == true), missing.Error);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清理失败不影响测试结论。
            }
        }
    }

    private static async Task TestRoundFourteenTechStack()
    {
        Console.WriteLine("\n[Round14] 技术栈节点：ZXing / CsvHelper / QuestPDF / TimeCrontab");

        var registry = new AlgorithmRegistry();
        registry.ScanAssembly(typeof(BarcodeNode).Assembly);

        foreach (var (key, name) in new[]
                 {
                     ("vision.barcode", "条码/二维码"),
                     ("io.saveCsv", "保存 CSV"),
                     ("io.pdfReport", "PDF 报告"),
                     ("logic.cron", "定时触发")
                 })
        {
            Check($"注册表包含{name}节点", registry.Find(key) is not null, key);
        }

        var barcode = registry.Find("vision.barcode");
        Check("条码节点支持码制选择", barcode?.Parameters.Any(p => p.Key == "Formats") == true);
        Check("条码节点支持多码检测", barcode?.Parameters.Any(p => p.Key == "Multi") == true);
        Check("条码节点保留外部命令兜底", barcode?.Parameters.Any(p => p.Key == "ExternalCommand") == true);

        // ZXing 生成 -> 节点解码，闭环验证识别链路。
        const string payload = "VISIONFLOW-ROUND14";
        var writer = new ZXing.BarcodeWriterPixelData
        {
            Format = ZXing.BarcodeFormat.QR_CODE,
            Options = new ZXing.QrCode.QrCodeEncodingOptions
            {
                Width = 200,
                Height = 200,
                Margin = 2,
                CharacterSet = "UTF-8"
            }
        };
        var pixels = writer.Write(payload);
        Check("ZXing 生成二维码像素", pixels.Width == 200 && pixels.Height == 200 && pixels.Pixels.Length > 0);

        using var qrMat = new Mat(pixels.Height, pixels.Width, MatType.CV_8UC3, Scalar.All(255));
        for (var y = 0; y < pixels.Height; y++)
        {
            for (var x = 0; x < pixels.Width; x++)
            {
                var index = (y * pixels.Width + x) * 4;
                var luminance = pixels.Pixels[index];
                qrMat.Set(y, x, new Vec3b(luminance, luminance, luminance));
            }
        }

        var decode = await new BarcodeNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "barcode-run",
            Node = new NodeDefinition { Name = "条码识别", TypeKey = "vision.barcode" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = qrMat },
            Parameters = Parameters(("Mode", "自动"), ("Formats", "常用"), ("Multi", "true"), ("Draw", "true"))
        });

        Check("条码节点执行成功", decode.Success, decode.Error);
        Check("条码节点识别出二维码内容",
            decode.Outputs.GetValueOrDefault("Text")?.ToString() == payload,
            decode.Outputs.GetValueOrDefault("Text")?.ToString());
        Check("条码节点输出条码数量为一",
            decode.Outputs.GetValueOrDefault("Count") is double count && Math.Abs(count - 1) < 1e-9,
            decode.Outputs.GetValueOrDefault("Count")?.ToString());
        Check("条码节点判定识别成功",
            decode.Outputs.GetValueOrDefault("Passed") is double passed && Math.Abs(passed - 1) < 1e-9);
        Check("条码明细包含码制与坐标",
            decode.Outputs.GetValueOrDefault("Codes")?.ToString()?.Contains("\"kind\":\"QR\"") == true);
        Check("条码节点输出标注图", decode.Outputs.GetValueOrDefault("Image") is IImagePayload);

        var oneDOnly = await new BarcodeNode().ExecuteAsync(new NodeExecutionContext
        {
            RunId = "barcode-1d",
            Node = new NodeDefinition { Name = "条码识别", TypeKey = "vision.barcode" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = qrMat },
            Parameters = Parameters(("Mode", "仅一维码"), ("Formats", "一维码"), ("Multi", "true"))
        });
        Check("仅一维码模式不误判二维码",
            oneDOnly.Success && oneDOnly.Outputs.GetValueOrDefault("Passed") is double p1 && Math.Abs(p1) < 1e-9);

        var tempDir = Path.Combine(Path.GetTempPath(), "visionflow-tech-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var snapshots = new ConcurrentDictionary<string, NodeOutputSnapshot>(StringComparer.Ordinal)
            {
                ["detect"] = new NodeOutputSnapshot
                {
                    NodeId = "detect",
                    NodeName = "模板匹配",
                    TypeKey = "vision.template",
                    Outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Score"] = 0.951,
                        ["X"] = 12.5
                    }
                }
            };

            var sharedState = new Dictionary<string, object?>
            {
                [RunSharedKeys.WorkflowName] = "smoke flow",
                [RunSharedKeys.NodeOutputs] = snapshots
            };

            var csvNode = new SaveCsvNode();
            var csvContext = new NodeExecutionContext
            {
                RunId = "run-csv",
                Node = new NodeDefinition { Name = "存CSV", TypeKey = "io.saveCsv" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Result"] = "PASS,含逗号" },
                Parameters = Parameters(
                    ("Folder", tempDir),
                    ("FileName", "records.csv"),
                    ("Encoding", "UTF-8 BOM"),
                    ("Append", "true")),
                SharedState = sharedState
            };

            var csv = await csvNode.ExecuteAsync(csvContext);
            Check("保存 CSV 节点执行成功", csv.Success, csv.Error);
            var csvPath = csv.Outputs.GetValueOrDefault("Path") as string;
            Check("CSV 文件已生成", csvPath is not null && File.Exists(csvPath), csvPath);

            if (csvPath is not null)
            {
                var raw = File.ReadAllBytes(csvPath);
                Check("CSV 使用 UTF-8 BOM 编码", raw.Length > 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF,
                    raw.Length > 3 ? $"{raw[0]:X2}{raw[1]:X2}{raw[2]:X2}" : "空文件");

                var content = File.ReadAllText(csvPath, Encoding.UTF8);
                Check("CSV 写入表头", content.Contains("运行时间") && content.Contains("流程名称"));
                Check("CSV 记录绑定节点数据", content.Contains("模板匹配.Score") && content.Contains("0.951"));
                Check("CSV 按 CsvHelper 规则转义逗号", content.Contains("\"PASS,含逗号\""), content);
                Check("CSV 首次写入返回一行", csv.Outputs.GetValueOrDefault("Rows") is double r && Math.Abs(r - 1) < 1e-9,
                    csv.Outputs.GetValueOrDefault("Rows")?.ToString());
            }

            var csvSecond = await csvNode.ExecuteAsync(csvContext);
            Check("CSV 追加写入累计行数",
                csvSecond.Success && csvSecond.Outputs.GetValueOrDefault("Rows") is double total && Math.Abs(total - 2) < 1e-9,
                csvSecond.Outputs.GetValueOrDefault("Rows")?.ToString());

            var semicolon = await new SaveCsvNode().ExecuteAsync(new NodeExecutionContext
            {
                RunId = "run-csv-semicolon",
                Node = new NodeDefinition { Name = "存CSV", TypeKey = "io.saveCsv" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Result"] = "NG" },
                Parameters = Parameters(
                    ("Folder", tempDir),
                    ("FileName", "semicolon.csv"),
                    ("Delimiter", ";"),
                    ("Append", "false")),
                SharedState = sharedState
            });
            Check("CSV 支持自定义分隔符", semicolon.Success, semicolon.Error);
            var semicolonPath = semicolon.Outputs.GetValueOrDefault("Path") as string;
            Check("CSV 分号分隔生效",
                semicolonPath is not null && File.ReadAllText(semicolonPath, Encoding.UTF8).Contains("运行时间;运行ID"),
                semicolonPath);

            using var preview = new Mat(120, 160, MatType.CV_8UC3, Scalar.All(60));
            Cv2.PutText(preview, "OK", new Point(20, 70), HersheyFonts.HersheySimplex, 1.6, Scalar.White, 3);

            var pdfNode = new PdfReportNode();
            var pdfResult = await pdfNode.ExecuteAsync(new NodeExecutionContext
            {
                RunId = "run-pdf",
                Node = new NodeDefinition { Name = "PDF报告", TypeKey = "io.pdfReport" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Image"] = preview,
                    ["Result"] = "OK"
                },
                Parameters = Parameters(
                    ("Folder", tempDir),
                    ("FileName", "report_test"),
                    ("Title", "冒烟检测报告"),
                    ("IncludeImage", "true"),
                    ("IncludeData", "true")),
                SharedState = sharedState
            });

            Check("PDF 报告节点执行成功", pdfResult.Success, pdfResult.Error);
            var pdfPath = pdfResult.Outputs.GetValueOrDefault("Path") as string;
            Check("PDF 文件已生成", pdfPath is not null && File.Exists(pdfPath), pdfPath);
            Check("PDF 扩展名正确", pdfPath?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true, pdfPath);

            if (pdfPath is not null)
            {
                var bytes = File.ReadAllBytes(pdfPath);
                Check("PDF 文件头为 %PDF", bytes.Length > 4 && Encoding.ASCII.GetString(bytes, 0, 4) == "%PDF",
                    bytes.Length > 4 ? Encoding.ASCII.GetString(bytes, 0, 4) : "空文件");
                Check("PDF 输出文件大小", pdfResult.Outputs.GetValueOrDefault("Bytes") is double size && size > 1000,
                    pdfResult.Outputs.GetValueOrDefault("Bytes")?.ToString());
                Check("PDF 判定为通过",
                    pdfResult.Outputs.GetValueOrDefault("Passed") is double pdfPassed && Math.Abs(pdfPassed - 1) < 1e-9);
            }

            var cronNode = new CronTriggerNode();
            var dueContext = new NodeExecutionContext
            {
                RunId = "run-cron",
                Node = new NodeDefinition { Name = "定时触发", TypeKey = "logic.cron" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                Parameters = Parameters(
                    ("Cron", "* * * * *"),
                    ("Format", "分 时 天 月 周"),
                    ("Mode", "命中判断"),
                    ("WindowSeconds", "120"))
            };

            var due = await cronNode.ExecuteAsync(dueContext);
            Check("定时触发节点执行成功", due.Success, due.Error);
            Check("每分钟计划必定命中", due.Outputs.GetValueOrDefault("IsDue") is double isDue && Math.Abs(isDue - 1) < 1e-9,
                due.Outputs.GetValueOrDefault("IsDue")?.ToString());
            Check("定时触发输出下次时间",
                due.Outputs.GetValueOrDefault("NextTime") is string nextTime
                && DateTime.TryParse(nextTime, out var parsedNext)
                && parsedNext > DateTime.Now.AddSeconds(-5),
                due.Outputs.GetValueOrDefault("NextTime")?.ToString());

            var miss = await new CronTriggerNode().ExecuteAsync(new NodeExecutionContext
            {
                RunId = "run-cron-miss",
                Node = new NodeDefinition { Name = "定时触发", TypeKey = "logic.cron" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                Parameters = Parameters(
                    ("Cron", "0 3 * * *"),
                    ("Mode", "命中判断"),
                    ("WindowSeconds", "1"))
            });
            Check("未到触发时刻返回不触发",
                miss.Success && miss.Outputs.GetValueOrDefault("IsDue") is double missDue && Math.Abs(missDue) < 1e-9,
                miss.Outputs.GetValueOrDefault("IsDue")?.ToString());

            var macro = await new CronTriggerNode().ExecuteAsync(CronMacroContext("run-cron-macro"));
            Check("cron 宏表达式 @minutely 可用", macro.Success, macro.Error);

            var invalid = await new CronTriggerNode().ExecuteAsync(new NodeExecutionContext
            {
                RunId = "run-cron-bad",
                Node = new NodeDefinition { Name = "定时触发", TypeKey = "logic.cron" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                Parameters = Parameters(("Cron", "not a cron"))
            });
            Check("非法 cron 表达式返回失败", !invalid.Success, invalid.Error);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清理失败不影响测试结论。
            }
        }
    }

    private static NodeExecutionContext CronMacroContext(string runId) => new()
    {
        RunId = runId,
        Node = new NodeDefinition { Name = "定时触发", TypeKey = "logic.cron" },
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
        Parameters = Parameters(("Cron", "@minutely"), ("WindowSeconds", "120"))
    };

    private static async Task TestRoundFifteenOnnxOcrAndScriptPaths()
    {
        Console.WriteLine("\n[48] 第十五轮：ONNX 模型过滤、PaddleOCR、脚本扩展路径");

        // 1. 所有 ONNX 节点的模型参数必须只接受 .onnx，不能是 jpg/png。
        var onnxNodes = new AlgorithmNodeBase[]
        {
            new YoloDetectNode(), new OnnxInferenceNode(), new AiClassificationNode(),
            new AiSegmentationNode(), new AiObbNode(), new OcrNode(), new CharacterDefectNode()
        };

        foreach (var node in onnxNodes)
        {
            var modelParams = node.Descriptor.Parameters
                .Where(p => p.Key.EndsWith("ModelPath", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Check($"{node.Descriptor.DisplayName} 声明的模型参数为 .onnx 过滤",
                modelParams.Count > 0 && modelParams.All(p =>
                    p.Filter is not null && p.Filter.Contains("*.onnx", StringComparison.OrdinalIgnoreCase)
                    && !p.Filter.Contains("*.jpg", StringComparison.OrdinalIgnoreCase)),
                string.Join(" | ", modelParams.Select(p => $"{p.Key}:{p.Filter ?? "<null>"}")));
        }

        // 2. 真实模型目录：5 个模型都要被 ORT 加载并推理，不允许崩溃。
        var modelDir = @"C:\Users\29361\Tianxi\modles";
        var hasModels = Directory.Exists(modelDir);
        Check("模型目录可访问", hasModels, modelDir);

        if (hasModels)
        {
            var cases = new (string File, int Width, int Height, bool SwapRb)[]
            {
                ("best.onnx", 640, 640, true),
                ("ch_PP-OCRv4_det_infer.onnx", 640, 640, true),
                ("ch_PP-OCRv4_rec_infer.onnx", 320, 48, true),
                ("ch_ppocr_mobile_v2.0_cls_infer.onnx", 192, 48, true)
            };

            foreach (var (file, width, height, swapRb) in cases)
            {
                var path = Path.Combine(modelDir, file);
                if (!File.Exists(path))
                {
                    Check($"{file} 存在", false, path);
                    continue;
                }

                try
                {
                    var model = OnnxSessionCache.Acquire(path);
                    var (w, h) = model.ResolveInputSize(width, height);
                    using var canvas = new Mat(h, w, MatType.CV_8UC3, Scalar.All(200));
                    var input = OnnxInputBuilder.FromBgr255(canvas, w, h, swapRb, letterbox: false,
                        out _, out _, out _);
                    var outputs = model.Run(input, null);
                    Check($"{file} 经 ORT 推理成功", outputs.Length > 0 && outputs[0].Total > 0,
                        $"输出 {outputs.Length} 个");
                }
                catch (Exception ex)
                {
                    Check($"{file} 经 ORT 推理成功", false, ex.Message);
                }
            }

            // RF-DETR 含 GridSample/LayerNormalization，OpenCV DNN 会原生崩溃，这里必须由 ORT 承载。
            var rfdetr = Path.Combine(modelDir, "best_rfdetr_nano.onnx");
            if (File.Exists(rfdetr))
            {
                try
                {
                    var model = OnnxSessionCache.Acquire(rfdetr);
                    // RF-DETR 的导出尺寸固定为 384×384，节点按模型元数据自适应，这里同样跟随。
                    var (w, h) = model.ResolveInputSize(640, 640);
                    using var canvas = new Mat(h, w, MatType.CV_8UC3, Scalar.All(180));
                    var input = OnnxInputBuilder.FromImageNet(canvas, w, h, out _, out _, out _);
                    var outputs = model.Run(input, null);
                    Check("best_rfdetr_nano.onnx 经 ORT 推理成功", outputs.Length > 0,
                        $"输入 {w}×{h}，输出 {outputs.Length} 个");
                }
                catch (Exception ex)
                {
                    Check("best_rfdetr_nano.onnx 经 ORT 推理成功", false, ex.Message);
                }
            }
        }

        // 3. PaddleOCR：字典与三模型串联识别。
        var charset = PaddleOcr.LoadCharset(null, out var charsetError);
        Check("内置 PaddleOCR 字典已加载", charset.Count > 6000,
            charsetError ?? $"共 {charset.Count} 个字符");

        if (hasModels)
        {
            using var page = new Mat(160, 640, MatType.CV_8UC3, Scalar.All(255));
            Cv2.PutText(page, "ABC123", new Point(20, 100), HersheyFonts.HersheySimplex, 2.2,
                Scalar.Black, 5, LineTypes.AntiAlias);

            var outcome = PaddleOcr.Recognize(
                page,
                Path.Combine(modelDir, "ch_PP-OCRv4_det_infer.onnx"),
                Path.Combine(modelDir, "ch_ppocr_mobile_v2.0_cls_infer.onnx"),
                Path.Combine(modelDir, "ch_PP-OCRv4_rec_infer.onnx"),
                null,
                Array.Empty<Rect>(),
                640, 0.3, 48, 320, 0.1, null, out var paddleError);

            Check("PaddleOCR 三模型串联不报错", paddleError is null,
                paddleError ?? string.Join(" | ", outcome.Select(o => o.Text)));
            Check("PaddleOCR 输出文本区域", outcome.Count > 0, $"识别到 {outcome.Count} 个区域");
            Check("PaddleOCR 识别内容包含测试字符",
                outcome.Any(o => o.Text.Contains("ABC", StringComparison.OrdinalIgnoreCase)
                                 || o.Text.Contains("123", StringComparison.Ordinal)),
                string.Join(" | ", outcome.Select(o => $"{o.Text}({o.Score:0.00})")));

            // 字符识别与字符缺陷检测两个节点都要能用这三个 PaddleOCR 模型。
            var paddleParams = Parameters(
                ("OcrMode", "PaddleOCR"),
                ("DetModelPath", Path.Combine(modelDir, "ch_PP-OCRv4_det_infer.onnx")),
                ("ClsModelPath", Path.Combine(modelDir, "ch_ppocr_mobile_v2.0_cls_infer.onnx")),
                ("RecModelPath", Path.Combine(modelDir, "ch_PP-OCRv4_rec_infer.onnx")),
                ("DetInputSize", "640"),
                ("DetThreshold", "0.3"),
                ("RecInputHeight", "48"),
                ("RecInputWidth", "320"),
                ("MinScore", "0.1"));

            foreach (var (node, label) in new (AlgorithmNodeBase Node, string Label)[]
                     {
                         (new OcrNode(), "字符识别"),
                         (new CharacterDefectNode(), "字符缺陷检测")
                     })
            {
                var nodeResult = await node.ExecuteAsync(new NodeExecutionContext
                {
                    RunId = "paddle-" + node.Descriptor.TypeKey,
                    Node = new NodeDefinition { Name = label, TypeKey = node.Descriptor.TypeKey },
                    Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Image"] = Wrap(page.Clone())
                    },
                    Parameters = paddleParams
                });

                var text = nodeResult.Outputs.TryGetValue("Text", out var tv) ? tv?.ToString() ?? string.Empty : string.Empty;
                Check($"{label} 可用 PaddleOCR 三模型",
                    nodeResult.Success && text.Length > 0,
                    string.Join(" | ", new[] { nodeResult.Error, nodeResult.Details, text }
                        .Where(s => !string.IsNullOrWhiteSpace(s))));
            }
        }

        // 4. Python 第三方包路径：嵌入式 Python 的 ._pth 会忽略 PYTHONPATH，
        //    driver 必须通过 VISIONFLOW_PYTHON_PATHS 注入 sys.path。
        var packageDir = Path.Combine(Path.GetTempPath(), "VisionFlow-pkg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var moduleDir = Path.Combine(packageDir, "vfextpkg");
            Directory.CreateDirectory(moduleDir);
            await File.WriteAllTextAsync(Path.Combine(moduleDir, "__init__.py"),
                "VERSION = '9.9'\n\ndef hello():\n    return 'vfextpkg-' + VERSION\n");

            var node = new PythonScriptNode();
            var result = await node.ExecuteAsync(new NodeExecutionContext
            {
                RunId = "py-path",
                Node = new NodeDefinition { Name = "Python", TypeKey = "script.python" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                Parameters = Parameters(
                    ("PythonPath", "python"),
                    ("PackagePaths", packageDir),
                    ("Script", "import vfextpkg\nctx.set_output('Text', vfextpkg.hello())\n"),
                    ("TimeoutMs", "60000"))
            });

            Check("Python 可导入指定目录下的第三方包",
                result.Success && result.Outputs.TryGetValue("Text", out var text)
                && text?.ToString() == "vfextpkg-9.9",
                string.Join(" | ", new[] { result.Error, result.Details, result.Outputs.TryGetValue("Text", out var t) ? t?.ToString() : null }
                    .Where(s => !string.IsNullOrWhiteSpace(s))));
        }
        finally
        {
            try
            {
                if (Directory.Exists(packageDir)) Directory.Delete(packageDir, recursive: true);
            }
            catch (IOException)
            {
                // 清理失败不影响结论。
            }
        }

        // 5. C# 脚本：引用程序集参数支持目录，一次加载目录内全部 DLL。
        var libDir = Path.Combine(Path.GetTempPath(), "VisionFlow-dll-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(libDir);
            var openCvPath = typeof(Mat).Assembly.Location;
            File.Copy(openCvPath, Path.Combine(libDir, Path.GetFileName(openCvPath)), overwrite: true);

            var node = new CSharpScriptNode();
            var result = await node.ExecuteAsync(new NodeExecutionContext
            {
                RunId = "cs-dir",
                Node = new NodeDefinition { Name = "C#", TypeKey = "script.csharp" },
                Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                Parameters = Parameters(
                    ("Code", "ctx.SetOutput(\"Text\", \"dll-dir-ok\");\nreturn \"dll-dir-ok\";"),
                    ("References", libDir),
                    ("TimeoutMs", "30000"))
            });

            Check("C# 脚本可按目录引用程序集并执行成功",
                result.Success && result.Outputs.TryGetValue("Text", out var text) && text?.ToString() == "dll-dir-ok",
                string.Join(" | ", new[] { result.Error, result.Outputs.TryGetValue("Text", out var t) ? t?.ToString() : null }
                    .Where(s => !string.IsNullOrWhiteSpace(s))));
        }
        finally
        {
            try
            {
                if (Directory.Exists(libDir)) Directory.Delete(libDir, recursive: true);
            }
            catch (IOException)
            {
                // 清理失败不影响结论。
            }
        }

        // 6. 主窗口以最大化启动。
        Check("主窗口默认最大化", ShellWindowIsMaximized(),
            "ShellWindow.xaml 未声明 WindowState=\"Maximized\"");
    }

    /// <summary>从源码目录读取 ShellWindow.xaml，确认主窗口启动即最大化。</summary>
    private static bool ShellWindowIsMaximized()
    {
        DirectoryInfo? directory;
        try
        {
            directory = new DirectoryInfo(AppContext.BaseDirectory);
        }
        catch
        {
            return false;
        }

        for (var i = 0; i < 8 && directory is not null; i++)
        {
            var candidate = Path.Combine(directory.FullName, "src", "VisionFlow.UI", "Views", "ShellWindow.xaml");
            if (File.Exists(candidate))
            {
                var text = File.ReadAllText(candidate);
                return text.Contains("WindowState=\"Maximized\"", StringComparison.OrdinalIgnoreCase);
            }

            directory = directory.Parent;
        }

        return false;
    }


    private static NodeParameters Parameters(params (string Key, string Value)[] values)
        => new(values.ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase));

    private static (WorkflowDefinition Workflow, NodeDefinition A, NodeDefinition B, NodeDefinition C, NodeDefinition D) BuildDiamond()
    {
        var workflow = new WorkflowDefinition { Name = "diamond" };
        var a = AddNode(workflow, "A");
        var b = AddNode(workflow, "B");
        var c = AddNode(workflow, "C");
        var d = AddNode(workflow, "D");
        AddEdge(workflow, a, b);
        AddEdge(workflow, b, c);
        return (workflow, a, b, c, d);
    }

    private static async Task TestRoundTwentyPerformanceAndMemory()
    {
        Console.WriteLine("\n[Round20] 性能追踪与算法吞吐/内存");

        PerfTrace.Enabled = true;
        PerfTrace.Reset();
        using (PerfTrace.Begin("运行 压测", "run", "perf-run"))
        {
            using (PerfTrace.Begin("节点 光照", "node", "perf-run", "n1"))
            {
                using (PerfTrace.Begin("算法 image.illumination", "algorithm", "perf-run", "n1"))
                {
                    await Task.Delay(5);
                }
            }
        }

        var snapshot = PerfTrace.Snapshot();
        Check("性能追踪采集到 span", snapshot.Spans.Count == 3, snapshot.Spans.Count.ToString());
        Check("性能追踪形成父子调用树",
            snapshot.Roots.Count == 1
            && snapshot.Roots[0].Children.Count == 1
            && snapshot.Roots[0].Children[0].Children.Count == 1);
        Check("性能追踪导出 Chrome Trace", PerfTrace.ToJson(snapshot).Contains("\"ph\":\"X\""));

        // 大分辨率下重复执行图像节点，观察耗时与内存是否收敛。
        using var source = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(90, 120, 160));
        Cv2.Circle(source, new Point(640, 360), 220, new Scalar(230, 230, 230), -1);
        Cv2.Rectangle(source, new Rect(80, 80, 360, 240), new Scalar(20, 40, 200), -1);

        var nodes = new IAlgorithmNode[]
        {
            new IlluminationCorrectionNode(),
            new ImageEnhanceNode(),
            new ColorConvertNode(),
            new SharpnessNode()
        };
        var contexts = new[]
        {
            ImageContext("image.illumination", source, Parameters(("Mode", "高斯背景"), ("Kernel", "31"))),
            ImageContext("image.enhance", source, Parameters(("Mode", "伽马"), ("Gamma", "1.6"))),
            ImageContext("image.colorconvert", source, Parameters(("Mode", "灰度"))),
            ImageContext("image.sharpness", source, Parameters(("Mode", "拉普拉斯方差"), ("MinScore", "1")))
        };

        // 预热，排除 JIT 与首次分配的干扰。
        for (var i = 0; i < nodes.Length; i++)
        {
            var warm = await nodes[i].ExecuteAsync(contexts[i]);
            (warm.Outputs.GetValueOrDefault("Image") as IDisposable)?.Dispose();
        }

        const int rounds = 12;
        var success = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var round = 0; round < rounds; round++)
        {
            for (var i = 0; i < nodes.Length; i++)
            {
                var result = await nodes[i].ExecuteAsync(contexts[i]);
                success &= result.Success;
                (result.Outputs.GetValueOrDefault("Image") as IDisposable)?.Dispose();
                (result.Outputs.GetValueOrDefault("Mask") as IDisposable)?.Dispose();
            }
        }

        sw.Stop();
        var perRound = sw.Elapsed.TotalMilliseconds / rounds;
        Check($"大图算法节点全部执行成功（{rounds} 轮）", success);
        Check($"单轮四节点平均耗时低于 1200ms（实测 {perRound:0.0}ms）", perRound < 1200, perRound.ToString("0.0"));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var retainedMb = GC.GetTotalMemory(true) / 1024.0 / 1024.0;
        Check($"重复执行后托管内存保持稳定（{retainedMb:0.0}MB）", retainedMb < 300, retainedMb.ToString("0.0"));

        PerfTrace.Reset();
    }

    private static void TestRoundTwentyOneAnnotationPipeline()
    {
        Console.WriteLine("\n[Round21] 自动标注：坐标回映射 / 切分 / COCO / YOLO-seg / CVAT");

        // 0) 授权边界已移除：默认即允许使用，SAM 默认开启。
        var defaults = new AnnotationInferenceOptions();
        Check("授权边界默认放行", defaults.LicenseConfirmed);
        Check("SAM 精修默认开启", defaults.UseSam);

        // 1) letterbox 坐标回映射：1920x1080 图缩放到 640x640，上下各 140 灰边。
        var mapper = new LetterboxMapper(new OpenCvSharp.Size(1920, 1080), 640, 640);
        var topLeft = mapper.ToOriginal(0, mapper.PadY);
        var center = mapper.ToOriginal(320, 320);
        var content = mapper.ContentRect;
        Check("坐标回映射：内容左上角回到原点", Math.Abs(topLeft.X) <= 1 && Math.Abs(topLeft.Y) <= 1,
            $"{topLeft.X},{topLeft.Y}");
        Check("坐标回映射：输入中心映射到原图中心", Math.Abs(center.X - 960) <= 1 && Math.Abs(center.Y - 540) <= 1,
            $"{center.X},{center.Y}");
        Check("坐标回映射：内容区域等于 letterbox 有效区",
            content.X == 0 && content.Y == 140 && content.Width == 640 && content.Height == 360,
            $"{content.X},{content.Y},{content.Width},{content.Height}");

        var tempDir = Path.Combine(Path.GetTempPath(), "visionflow-annotation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            // 2) 图级切分：同一张图的所有目标必须落入同一个 split，且相同种子可复现。
            var splitImages = new List<AnnotationImage>();
            for (var i = 0; i < 5; i++)
            {
                var path = Path.Combine(tempDir, $"split{i}.png");
                using (var mat = new Mat(80, 100, MatType.CV_8UC3, new Scalar(40 + i * 20, 90, 140)))
                {
                    Cv2.ImWrite(path, mat);
                }

                var image = new AnnotationImage { Path = path, FileName = $"split{i}.png", Width = 100, Height = 80 };
                image.Objects.Add(new AnnotationObject
                {
                    ClassId = 0,
                    ClassName = "cat",
                    Polygon = MaskGeometry.RectanglePolygon(new OpenCvSharp.Rect(10, 10, 20, 20))
                });
                image.Objects.Add(new AnnotationObject
                {
                    ClassId = 1,
                    ClassName = "dog",
                    Polygon = MaskGeometry.RectanglePolygon(new OpenCvSharp.Rect(50, 30, 24, 18))
                });
                splitImages.Add(image);
            }

            var splitOptions = new AnnotationInferenceOptions
            {
                TrainRatio = 0.6,
                ValidRatio = 0.2,
                TestRatio = 0.2,
                SplitSeed = 7
            };
            var splitSummary = SplitPlanner.Assign(splitImages, splitOptions);
            var firstSplits = splitImages.Select(image => image.Split).ToArray();
            var repeatSummary = SplitPlanner.Assign(splitImages, splitOptions);
            Check("切分数量之和等于图像数", splitSummary.Total == 5, splitSummary.Total.ToString());
            Check("相同随机种子切分可复现",
                firstSplits.SequenceEqual(splitImages.Select(image => image.Split))
                && repeatSummary.Train == splitSummary.Train
                && repeatSummary.Valid == splitSummary.Valid
                && repeatSummary.Test == splitSummary.Test);

            var splitProject = new AnnotationProject { Name = "split" };
            splitProject.ClassNames.AddRange(new[] { "cat", "dog" });
            splitProject.Settings = splitOptions;
            foreach (var image in splitImages) splitProject.Images.Add(image);

            var splitRoot = Path.Combine(tempDir, "yolo-split");
            var splitResult = AnnotationDatasetExporter.ExportYoloSeg(splitProject, splitRoot, copyImages: true);

            var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var perSplitConsistent = true;
            foreach (var split in new[] { "train", "valid", "test" })
            {
                foreach (var file in Directory.EnumerateFiles(Path.Combine(splitRoot, "images", split), "*.png"))
                {
                    var stem = Path.GetFileNameWithoutExtension(file);
                    seenStems.Add(stem);
                    var labelPath = Path.Combine(splitRoot, "labels", split, stem + ".txt");
                    if (!File.Exists(labelPath) || File.ReadAllLines(labelPath).Length != 2)
                    {
                        perSplitConsistent = false;
                    }
                }
            }

            Check("每个 split 的图像都有对应标签且目标数一致", perSplitConsistent);
            Check("同一张图只出现在一个 split", seenStems.Count == 5, seenStems.Count.ToString());
            Check("YOLO-seg 导出图像数与切分统计一致", splitResult.Images == 5 && splitResult.Split.Total == 5);
            Check("YOLO-seg 生成 data.yaml",
                File.Exists(Path.Combine(splitRoot, "data.yaml"))
                && File.ReadAllText(Path.Combine(splitRoot, "data.yaml")).Contains("train: images/train"));

            // 3) COCO 字段完整性与 bbox 来源（多边形外接矩形）。
            var cocoPath = Path.Combine(tempDir, "coco.png");
            using (var mat = new Mat(400, 400, MatType.CV_8UC3, new Scalar(120, 80, 40)))
            {
                Cv2.ImWrite(cocoPath, mat);
            }

            var cocoProject = new AnnotationProject { Name = "coco" };
            cocoProject.ClassNames.AddRange(new[] { "cat", "dog" });
            cocoProject.Settings = new AnnotationInferenceOptions
            {
                TrainRatio = 1,
                ValidRatio = 0,
                TestRatio = 0,
                SplitSeed = 1
            };

            var cocoImage = new AnnotationImage { Path = cocoPath, FileName = "coco.png", Width = 400, Height = 400 };
            var cocoObject = new AnnotationObject
            {
                ClassId = 1,
                ClassName = "dog",
                Source = AnnotationObjectSource.Sam,
                Polygon = MaskGeometry.RectanglePolygon(new OpenCvSharp.Rect(10, 20, 100, 130))
            };
            cocoImage.Objects.Add(cocoObject);
            cocoProject.Images.Add(cocoImage);

            var cocoRoot = Path.Combine(tempDir, "coco-dataset");
            var cocoResult = AnnotationDatasetExporter.ExportCoco(cocoProject, cocoRoot, copyImages: true);
            var cocoFile = Path.Combine(cocoRoot, "annotations", "instances_train.json");
            Check("COCO 生成 instances_train.json 并复制图像",
                File.Exists(cocoFile) && cocoResult.Images == 1 && cocoResult.Objects == 1);

            if (File.Exists(cocoFile))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(cocoFile));
                var root = document.RootElement;
                Check("COCO 顶层字段完整",
                    root.TryGetProperty("info", out _)
                    && root.TryGetProperty("licenses", out _)
                    && root.TryGetProperty("categories", out _)
                    && root.TryGetProperty("images", out _)
                    && root.TryGetProperty("annotations", out _));

                var annotations = root.GetProperty("annotations");
                var annotation = annotations[0];
                var bbox = annotation.GetProperty("bbox").EnumerateArray().Select(value => value.GetDouble()).ToArray();
                var segmentation = annotation.GetProperty("segmentation")[0];
                Check("COCO bbox 来自多边形外接矩形",
                    bbox.Length == 4
                    && Math.Abs(bbox[0] - 10) < 0.01
                    && Math.Abs(bbox[1] - 20) < 0.01
                    && Math.Abs(bbox[2] - 100) < 0.01
                    && Math.Abs(bbox[3] - 130) < 0.01,
                    string.Join(",", bbox.Select(value => value.ToString("0.##"))));
                Check("COCO segmentation 为展平多边形", segmentation.GetArrayLength() == 8,
                    segmentation.GetArrayLength().ToString());
                Check("COCO area 与 iscrowd 完整",
                    Math.Abs(annotation.GetProperty("area").GetDouble() - 13000) < 1
                    && annotation.GetProperty("iscrowd").GetInt32() == 0);
                Check("COCO 类别继承原始 ClassId（category_id = ClassId + 1）",
                    annotation.GetProperty("category_id").GetInt32() == 2);
                Check("COCO 图像字段完整",
                    root.GetProperty("images")[0].TryGetProperty("file_name", out _)
                    && root.GetProperty("images")[0].TryGetProperty("width", out _)
                    && root.GetProperty("images")[0].TryGetProperty("height", out _));
            }

            // 4) YOLO-seg 标签为归一化多边形，类别 id 保留原值。
            var yoloRoot = Path.Combine(tempDir, "yolo-coco-image");
            var yoloResult = AnnotationDatasetExporter.ExportYoloSeg(cocoProject, yoloRoot, copyImages: true);
            var labelFile = Path.Combine(yoloRoot, "labels", "train", "coco.txt");
            Check("YOLO-seg 生成归一化标签", File.Exists(labelFile) && yoloResult.Objects == 1);
            if (File.Exists(labelFile))
            {
                var tokens = File.ReadAllText(labelFile)
                    .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var normalized = tokens.Skip(1).Select(token => double.Parse(token, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                Check("YOLO-seg 首列为类别 id 且坐标归一化",
                    tokens[0] == "1"
                    && normalized.Length == 8
                    && normalized.All(value => value >= 0 && value <= 1));
            }

            // 5) 人工/笔刷精修只改边界，不改类别与来源。
            using (var mask = MaskGeometry.PolygonToMask(cocoObject.Polygon, 400, 400))
            {
                MaskGeometry.PaintStroke(mask,
                    new[] { new AnnotationPoint(10, 20), new AnnotationPoint(200, 210) },
                    8,
                    erase: false);
                var refined = MaskGeometry.MaskToPolygon(mask, 256, 0.002);
                if (refined.Count >= 3) cocoObject.Polygon = refined;
            }

            cocoObject.NotifyGeometryChanged();
            Check("笔刷精修后类别与来源保持不变",
                cocoObject.ClassId == 1
                && cocoObject.ClassName == "dog"
                && cocoObject.Source == AnnotationObjectSource.Sam
                && cocoObject.Polygon.Count >= 3,
                $"class={cocoObject.ClassId}, points={cocoObject.Polygon.Count}");

            // 6) CVAT for images 1.1 XML 结构。
            var cvatPath = Path.Combine(tempDir, "cvat.xml");
            var cvatResult = AnnotationDatasetExporter.ExportCvat(cocoProject, cvatPath);
            Check("CVAT 导出 XML 成功", File.Exists(cvatPath) && cvatResult.Objects == 1);
            if (File.Exists(cvatPath))
            {
                var xml = XDocument.Load(cvatPath);
                var root = xml.Root!;
                var image = root.Elements("image").FirstOrDefault();
                var polygon = image?.Elements("polygon").FirstOrDefault();
                Check("CVAT 版本与标签结构正确",
                    root.Element("version")?.Value == "1.1"
                    && root.Element("meta")?.Element("task")?.Element("labels")?.Elements("label").Any() == true);
                Check("CVAT 图像尺寸与多边形标签正确",
                    image?.Attribute("width")?.Value == "400"
                    && image.Attribute("height")?.Value == "400"
                    && polygon?.Attribute("label")?.Value == "dog"
                    && polygon.Attribute("points")?.Value.Contains(',') == true);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // 临时目录清理失败不影响测试结论。
            }
        }
    }

    private static NodeDefinition AddNode(WorkflowDefinition workflow, string name, string typeKey = "test.node")
    {
        var node = new NodeDefinition { Name = name, TypeKey = typeKey };
        workflow.Nodes.Add(node);
        return node;
    }

    private static void AddEdge(
        WorkflowDefinition workflow,
        NodeDefinition source,
        NodeDefinition target,
        string port = "Image")
        => workflow.Edges.Add(new EdgeDefinition
        {
            SourceNodeId = source.Id,
            TargetNodeId = target.Id,
            SourcePort = port,
            TargetPort = port
        });

    private static int IndexOf(DagAnalysisResult analysis, NodeDefinition node)
    {
        for (var i = 0; i < analysis.Order.Count; i++)
        {
            if (ReferenceEquals(analysis.Order[i], node)) return i;
        }

        return -1;
    }

    private static void Check(string name, bool condition, string? detail = null)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}{(string.IsNullOrWhiteSpace(detail) ? string.Empty : "  → " + detail)}");
        }
    }
}

internal sealed class FakeImage : IImagePayload
{
    public FakeImage(string name) => Name = name;

    public string Name { get; }

    public int Width => 8;

    public int Height => 8;

    public int Channels => 3;
}

internal sealed class RecordingObserver : IExecutionObserver
{
    private readonly object _sync = new();

    public List<NodeExecutionState> States { get; } = new();

    public List<double> ProgressValues { get; } = new();

    public double LastRunProgress { get; private set; }

    public List<string> Logs { get; } = new();

    public void OnRunStarted(RunContext context)
    {
        lock (_sync) Logs.Add($"start:{context.RunId}");
    }

    public void OnRunProgress(RunContext context, double progress, string message)
    {
        lock (_sync)
        {
            LastRunProgress = progress;
            ProgressValues.Add(progress);
        }
    }

    public void OnNodeStateChanged(RunContext context, NodeExecutionState state)
    {
        lock (_sync) States.Add(state);
    }

    public void OnNodeProgress(RunContext context, string nodeId, double progress, string? message)
    {
        lock (_sync) ProgressValues.Add(progress);
    }

    public void OnLog(RunContext context, string level, string message)
    {
        lock (_sync) Logs.Add($"{level}:{message}");
    }

    public void OnRunCompleted(RunContext context, RunSummary summary)
    {
        lock (_sync) Logs.Add($"completed:{summary.Status}");
    }
}

internal sealed class MemoryCheckpointStore : ICheckpointStore
{
    private readonly ConcurrentDictionary<string, string> _json = new(StringComparer.Ordinal);

    private static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);

    public Task SaveAsync(RunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        _json[checkpoint.RunId] = System.Text.Json.JsonSerializer.Serialize(checkpoint, Options);
        return Task.CompletedTask;
    }

    public Task<RunCheckpoint?> LoadAsync(string runId, CancellationToken cancellationToken = default)
    {
        var checkpoint = _json.TryGetValue(runId, out var json)
            ? System.Text.Json.JsonSerializer.Deserialize<RunCheckpoint>(json, Options)
            : null;
        return Task.FromResult(checkpoint);
    }

    public Task DeleteAsync(string runId, CancellationToken cancellationToken = default)
    {
        _json.TryRemove(runId, out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListIncompleteRunIdsAsync(CancellationToken cancellationToken = default)
    {
        var ids = new List<string>();
        foreach (var (id, json) in _json)
        {
            var checkpoint = System.Text.Json.JsonSerializer.Deserialize<RunCheckpoint>(json, Options);
            if (checkpoint?.Status is RunStatus.Running or RunStatus.Paused or RunStatus.Failed)
            {
                ids.Add(id);
            }
        }

        return Task.FromResult<IReadOnlyList<string>>(ids);
    }
}

internal sealed class MemoryArtifactStore : IRunArtifactStore
{
    private readonly ConcurrentDictionary<string, object> _artifacts = new(StringComparer.Ordinal);

    public bool CanStore(object? value) => value is FakeImage;

    public Task<string> SaveAsync(string runId, string nodeId, string port, object value, CancellationToken cancellationToken = default)
    {
        var path = $"mem://{runId}/{nodeId}/{port}";
        _artifacts[path] = value;
        return Task.FromResult(path);
    }

    public Task<object?> LoadAsync(string artifactPath, CancellationToken cancellationToken = default)
    {
        _artifacts.TryGetValue(artifactPath, out var value);
        return Task.FromResult(value);
    }
}
