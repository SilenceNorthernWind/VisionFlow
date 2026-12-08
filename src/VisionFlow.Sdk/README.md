# VisionFlow.Sdk

把 VisionFlow 视觉工作流嵌入其它 C# 程序：加载工作流 JSON 或代码搭建流程，运行后
直接拿到 `VisionResult[]` 数组，并按数据类型解析出位姿、几何、测量、颜色、Blob、文字等结果。

公开 API 只暴露本包自己的契约类型，不引用任何内部模型、引擎或 UI 类型。

## 安装

```bash
dotnet add package VisionFlow.Sdk
```

## 快速开始

```csharp
using VisionFlow.Sdk;

var json = File.ReadAllText("workflow.vflow.json");
var run = await VisionFlowRunner.ExecuteAsync(json);

if (!run.Success)
{
    Console.WriteLine($"运行失败：{run.Error}");
    return;
}

// 主输出：结构化结果数组
foreach (VisionResult result in run.VisionResults)
{
    Console.WriteLine($"{result.TypeKey} 中心=({result.X:0.##},{result.Y:0.##}) 分数={result.Score:0.###} 角度={result.Angle:0.##} 合格={result.Passed}");

    // 按具体数据类型解析
    if (result.Pose is { } pose)
    {
        Console.WriteLine($"位姿 X={pose.X:0.###} Y={pose.Y:0.###} 角度={pose.Angle:0.###}° 尺度={pose.Scale:0.###}");
    }

    if (result.Measurement is { } m)
    {
        Console.WriteLine($"测量 {m.MeasureType}={m.Value:0.###}{m.Unit} 规格[{m.Min},{m.Max}] 合格={m.Passed}");
    }

    if (result.Geometry is { } g)
    {
        Console.WriteLine($"几何 {g.GeometryKind} 中心=({g.X:0.##},{g.Y:0.##}) 半径={g.Radius:0.##} 面积={g.Area:0.##} 点数={g.Count}");
    }

    if (result.Color is { } c)
    {
        Console.WriteLine($"颜色 {c.Hex} B={c.B:0} G={c.G:0} R={c.R:0} 亮度={c.Brightness:0.##}");
    }

    if (result.Blobs is { } blobs)
    {
        Console.WriteLine($"Blob {blobs.Count} 个，总面积 {blobs.TotalArea:0.##}");
        foreach (var item in blobs.Items)
        {
            Console.WriteLine($"  目标 ({item.X:0.##},{item.Y:0.##}) {item.Width:0.##}×{item.Height:0.##} 面积={item.Area:0.##}");
        }
    }

    if (result.Texts is { } text)
    {
        Console.WriteLine($"文字 “{text.Text}” 置信度={text.Score:0.##} 区域数={text.RegionCount}");
    }

    // 也可以遍历该节点的全部输出数据
    foreach (VisionData data in result.Data)
    {
        Console.WriteLine($"  端口 {data.PortName} → {data.Kind}：{data}");
    }
}

// 按节点 Id、节点名或类型键查找
var match = run.GetVisionResult("轮廓匹配");
```

## 代码搭建流程

```csharp
await using var runner = new VisionFlowRunner();

var workflow = VisionWorkflow.Create("上线检测", "读取相机图像并识别条码");

string camera = workflow.AddNode("image.source", "图像源", new Dictionary<string, string>
{
    ["SourceType"] = "File",
    ["FilePath"] = @"D:\images\part.png"
});

string barcode = workflow.AddNode("vision.barcode", "条码识别");
workflow.Connect(camera, barcode, targetPort: "Image");

workflow.Save(@"D:\workflows\inspect.vflow.json");

var run = await runner.RunAsync(workflow);
var seeded = await runner.RunToNodeAsync(workflow, barcode);
```

`VisionFlowRunResult` 同时提供 `Nodes`（每个节点的状态、耗时、指标、输出数据）
与 `VisionResults`（只包含结构化视觉结果）。图像输出是 `VisionImageData`，
可直接 `Save(path)` 或 `ToBytes()` 落盘，不需要接触任何图像库类型。
## 常用成员

| 类型 | 用途 |
| --- | --- |
| `VisionFlowRunner` | 入口。`RunAsync` / `RunJsonAsync` / `RunFileAsync` / `RunToNodeAsync` / `ExecuteAsync` |
| `VisionWorkflow` | 工作流构造与读写（`Create` / `Parse` / `Load` / `AddNode` / `Connect` / `Save` / `ToJson`） |
| `VisionRunResult` | 一次运行的结果，主输出是 `VisionResults` |
| `VisionNodeRunInfo` | 单节点状态、耗时、指标与输出数据 |
| `VisionResult` | 单节点结构化结果，含 `Geometry` / `Measurement` / `Pose` / `Color` / `Blobs` / `Texts` / `Point` / `Aggregate` 属性 |
| `VisionData` 及其子类 | 各具体数据类型的强类型视图 |
| `VisionNodeTypeInfo` | 节点类型元信息，`NodeTypes` / `FindNodeType` 返回 |

## 依赖与运行环境

- .NET 10
- OpenCvSharp4 运行库（由包依赖自动引入）
- Python 脚本节点需要本机 Python，默认自动查找；也可设置环境变量 `VISIONFLOW_PYTHON`
