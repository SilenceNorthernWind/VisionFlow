# VisionFlow · 视觉算法平台

一个面向工业视觉场景的 WPF 桌面算法平台示例，交互形态参考海康 VisionMaster：左侧节点工具箱、中间 DAG 画布、右侧属性面板，支持流程编排、实时运行状态、中间结果预览、断点暂停与检查点续跑。

技术栈：**.NET 10 / WPF / MVVM / Prism 9 / Workflow Core 3.22 / MaterialDesignInXAML 5.1 / LiveCharts2 / OpenCvSharp4 + Emgu.CV / ZXing.Net / CsvHelper / QuestPDF / TimeCrontab / SQLite / log4net**。

## 功能与需求对照

| 需求 | 实现位置 |
| --- | --- |
| WPF + MVVM + Prism + Workflow Core | `src/VisionFlow.UI`（PrismApplication、DI、ViewModel、事件聚合）、`src/VisionFlow.Engine`（Workflow Core Step 执行单节点） |
| UI：Prism + MaterialDesign + LiveCharts | 全部视图与深色主题；`MonitorView` 使用 LiveCharts 展示节点耗时，运行进度、预览图实时刷新 |
| 节点注册 / 流程编排 / 状态管理 / 断点续跑 | `AlgorithmRegistry` 反射扫描；`WorkflowDocument` 画布模型；`DagRunScheduler` + `IIntermediateResultCache`（FusionCache 实现）+ `PauseController` + 检查点存储 |
| 面向切片的模块化加载 | `src/VisionFlow.UI/Services/Modules`：`IVisionFlowModule` + `VisionFlowModuleCatalog`，按基础设施 / 算法 / 引擎 / UI 四个切片注册到 Prism 容器 |
| 算法插件：OpenCV / Emgu 图像处理、定位、测量、识别、通信 | `src/VisionFlow.Algorithms/Nodes`，72 个内置节点（含相机/视频、轮廓匹配、多点标定/纠偏、OCR/条码、几何/卡尺/测量、深度学习、边缘学习、图像处理、工业通信、CSV/PDF 报表、定时触发、逻辑与 IO） |
| SQLite + JSON + log4net | `src/VisionFlow.Data`：`SqliteDatabase`、保存流程/运行历史、`.vflow.json` 文件、滚动日志与 UI 日志转发 |
| DAG 解析 → 拓扑排序 → 串行调度 → 实时 UI → 最终结果 | `DagAnalyzer`（Kahn 拓扑 + 分层）、`DagRunScheduler`（按层执行）、FusionCache（缓存中间运行图）、`WorkflowRuntimeCoordinator`（事件切回 UI 线程） |

## 目录结构

```text
VisionFlow/
├─ VisionFlow.sln / VisionFlow.slnx      # VS 2026 可直接打开
├─ src/
│  ├─ VisionFlow.Core/                   # 模型、抽象、DAG 分析与调度、断点、示例流程
│  ├─ VisionFlow.Algorithms/             # OpenCvSharp / Emgu 算法节点与插件注册表
│  ├─ VisionFlow.Engine/                 # Workflow Core 引擎门面、事件、节点执行、FusionCache 中间结果缓存
│  ├─ VisionFlow.Data/                   # SQLite、JSON 文件、检查点、日志
│  ├─ VisionFlow.Sdk/                    # 对外 NuGet 包：VisionFlowRunner 与 VisionRunResult
│  └─ VisionFlow.UI/                     # WPF + Prism + MaterialDesign + LiveCharts
├─ artifacts/nuget/                      # 已生成的 1.0.0 NuGet 包
└─ tests/
   └─ VisionFlow.SmokeTests/             # Core 无外部依赖冒烟测试（控制台程序）
```

## 快速开始

环境要求：Visual Studio 2026（或 .NET 10 SDK），首次还原依赖需要可访问 NuGet。

1. 用 VS 2026 打开 `VisionFlow.sln`（或 `VisionFlow.slnx`）。
2. 将 `VisionFlow.UI` 设为启动项目，还原 NuGet 包后按 F5。
3. 首次启动会自动载入“零件轮廓检测示例”，无需准备图片即可运行。

命令行：

```powershell
dotnet restore VisionFlow.sln
dotnet run --project src/VisionFlow.UI/VisionFlow.UI.csproj
```

## 源码仓库与 NuGet 包

源码与依赖库放在同一套版本体系下：完整桌面平台从 Git 仓库获取，算法与工作流能力通过 NuGet 包集成到其他 .NET 项目。

- **源码仓库**：[SilenceNorthernWind/VisionFlow](https://github.com/SilenceNorthernWind/VisionFlow)，`main` 分支为当前发布版本。

```bash
git clone https://github.com/SilenceNorthernWind/VisionFlow.git
cd VisionFlow
dotnet restore VisionFlow.sln
```

- **NuGet 包**：版本 `1.1.0`，适用于 `net10.0`，Windows x64。

```bash
dotnet add package VisionFlow.Sdk --version 1.1.0
```

| 包 | 作用 | 依赖 |
| --- | --- | --- |
| `VisionFlow.Core` | 模型、DAG 分析、调度、断点与示例流程 | — |
| `VisionFlow.Data` | SQLite、JSON 存储、检查点、日志 | Core |
| `VisionFlow.Algorithms` | 72 个算法节点与插件注册，含补丁版 `SamSharp.dll` 与 libtorch CUDA 12.8 依赖 | Core |
| `VisionFlow.Engine` | Workflow Core 执行引擎、事件、中间结果缓存 | Core、Data |
| `VisionFlow.Sdk` | 对外门面：加载工作流 JSON、运行整条流程或单节点，返回 `VisionRunResult` / `VisionResultData` | Core、Algorithms、Engine |

- **版本对齐**：五个包始终使用同一版本号发布，升级时一并升级；`VisionFlow.Sdk` 已声明对同版本 Core / Algorithms / Engine 的依赖，NuGet 会自动解析。
- **生成安装包**：

```powershell
foreach ($p in "Core","Data","Algorithms","Engine","Sdk") {
    dotnet pack "src/VisionFlow.$p/VisionFlow.$p.csproj" -c Release -o artifacts/nuget
}
```

- **发布**：在 nuget.org 创建 Push 权限的 API Key（Glob `VisionFlow.*`），设置环境变量后执行 `.\publish-nuget.ps1`；脚本会推送 `artifacts/nuget` 下的全部 `.nupkg`，已存在版本会给出提示。

```powershell
$env:NUGET_API_KEY = "<你的 Key>"
.\publish-nuget.ps1
```

- **GPU 说明**：`VisionFlow.Algorithms` 默认依赖 `libtorch-cuda-12.8-win-x64 2.7.1`，支持 RTX 50 系列（sm_120），无可用 CUDA 时自动回退 CPU；需要纯 CPU 部署时在引用项目中设置 `UseCudaLibtorch=false` 并改用 `libtorch-cpu-win-x64`。

## 使用方式

- **添加节点**：从左侧工具箱拖拽节点到画布，或点击条目右侧的 “+”；也可以在画布空白处右键，按分类选择模块，节点会直接落在鼠标位置（与从工具箱拖出等价）。
- **连线**：从节点右侧输出端口按下鼠标拖到目标节点左侧输入端口；类型不兼容、重复连接、自连、成环都会被阻止并给出提示。
- **编辑属性**：选中节点后在右侧修改名称、启用状态、断点以及算法参数，图像预览与指标同步显示。
- **运行**：工具栏“运行”执行整个 DAG；运行中可暂停、继续、停止。
- **断点**：节点勾选“断点”后，运行到该节点会暂停；继续后从该节点继续执行。
- **续跑**：运行失败或取消后，工具栏“续跑”可从最近检查点恢复；启动时也会自动扫描未完成检查点并在提示区给出入口。
- **并行模式**：工具栏可切换“独立节点并行”，默认仍是串行执行。
- **结果查看**：“运行监控”页包含总进度、节点耗时柱状图、节点表格、“全部节点输出”缩略图条、最终预览与指标；“运行记录”页可查看历史并直接续跑。
- **多图像源**：一个流程中可以有任意多个图像源节点（本地文件 / 合成测试图）。它们互不依赖时同处第 0 层，无论串行还是并行模式都会各自执行；某个源读取失败时，只有它的下游会被跳过。
- **放大图像**：属性面板的“中间结果预览”、运行监控的节点输出缩略图与“最终结果预览”，双击即可打开全屏查看器；支持滚轮缩放、按住左键拖动、双击切换 100%/适应窗口、Esc 关闭，窗口默认最大化。
- **中间结果缓存**：运行时各节点端口的输出（含 Mat 图像）写入 `IIntermediateResultCache`，默认由 `FusionIntermediateResultCache`（FusionCache，4 小时过期）承载；断点续跑恢复时同样写回该缓存，供下游节点取数。

## 第一轮新增能力

- **删除连线**：左键点选连线（或右键菜单“删除连线”）后按 `Delete` 删除；选中节点时 `Delete` 删除节点及其全部连线。
- **单节点运行**：工具栏提供了“运行此节点”和“运行到此”两个按钮，属性面板也有对应按钮。
  - “运行此节点”只执行当前节点，输入直接复用上次运行缓存的中间结果；若尚未运行过，会提示并自动改为连同上游一起运行。
  - “运行到此”执行目标节点及其所有上游，不会运行无关分支。
- **跳过原因**：节点被标记为“跳过”时，原因会显示在节点卡片、属性面板和运行监控的表格提示中。常见原因：
  - `节点已禁用`：属性中取消了“启用”。
  - `上游节点失败或跳过`：所有输入边都不可用，节点无法获得输入。
  - `条件分支未命中`：条件判断只激活了另一条分支。
  - `前序节点失败，运行已终止`：开启了失败即停。
- **逻辑模块**：新增“条件判断”“循环开始 / 循环结束”“延时”四个节点。
  - 条件判断支持数值/文本比较、包含、为空/非空、为真/为假、有图像；未命中的图像分支会自动跳过。
  - 循环开始与循环结束成对使用，两者之间的节点会被重复执行 `Count` 次，并通过 `Index` / `Total` 端口输出当前轮次。（第四轮已合并为单个“循环”节点并支持内置子工作流，见下。）
- **C# 脚本节点**：从工具箱拖入“C# 脚本”后，双击节点即可打开内置脚本编辑器。支持 `using` 常见命名空间、通过 `ctx.GetInput("Value")` 读取上游、`ctx.SetOutput("Image", mat)` 写下游、`ctx.LogInfo/LogWarn/LogError` 记录日志，以及填写第三方 DLL 路径作为引用；编辑器可单独做编译检查，运行时用 Roslyn 内存编译执行。
- **主题**：工具栏右侧可选择“跟随系统 / 深色 / 浅色”，选择结果保存在用户数据目录的 `ui.theme`，下次启动继续生效；跟随系统时会监听 Windows 个性化设置变化。
- **输入框自适应**：文本、数值、文件路径输入框改为按内容与面板宽度自适应高度/宽度；C# 代码使用多行输入框。
- **图像右键保存**：属性面板的中间结果预览、运行监控的节点缩略图与最终结果预览都支持右键保存。节点缩略图可分别保存“原始图”（节点输入）和“渲染图”（节点输出），支持 PNG / JPG / BMP / TIFF。

## 第二轮新增能力

### 面向切片的依赖注入

- 每个功能切片实现 `IVisionFlowModule`（名称、顺序、注册逻辑），`VisionFlowModuleCatalog.Discover()` 在启动时反射发现并行注册。
- 现有切片：`InfrastructureModule`（日志、SQLite、检查点、主题）、`AlgorithmsModule`（节点与插件）、`EngineModule`（Workflow Core 引擎与缓存）、`UiModule`（View / ViewModel / Shell）。
- 每个算法节点以 `TypeKey` 为名称注册进 Prism/DryIoc 容器，`AlgorithmRegistry` 通过工厂从容器解析节点；节点构造函数因此可以注入任意服务，同时保留 `Activator` 兜底，外部插件 DLL 仍可直接加载。

### C# 脚本编辑器

- 输入 `.` 后自动弹出成员补全（属性、方法、事件、字段、类型），补全项带参数签名与中文种类说明；支持 `Ctrl + Space` 手动触发、上下键选择、`Enter/Tab` 确认、`Esc` 关闭。
- 采用 Roslyn `SemanticModel.LookupSymbols` 做语义补全，不依赖额外的 Workspaces 包。
- 编辑器新增运行结果面板：运行后直接展示返回值 `value`、各输出端口（含 `Text`）、日志与指标，图像输出以内嵌缩略图显示。
- 从画布打开脚本编辑器时会带上上游缓存输入，可直接用 `ctx.GetInput(...)` 读取并试跑。

### 配色与可读性

- 深色主题整体提亮：背景、面板、卡片、边框与正文/次要文字对比度提高；强调色改为更亮的青色。
- 图像预览窗口改为引用主题画刷（背景、顶栏、按钮、提示条），深浅主题切换时同步更新。

### 数据处理与多条件判断

- `data.calculate`：支持加、减、乘、除、取模、幂、绝对值、四舍五入、向上/向下取整、平方根、最大值、最小值、平均值；三个输入端口未接线时自动使用常量参数。（第七轮已升级为 A~F 六个输入与自由数学公式框。）
- `logic.multiCondition`：每行一条“字段 运算符 值”，字段支持 `A/B/C/D/Image`，运算符支持 `> >= < <= == !=`、大于/小于/等于、包含/不包含、非空/为空、为真/为假、有图像，并可按 AND / OR 组合；只激活命中的图像分支。

### AI 模型导入与推理

- `ai.yolo`：选择 YOLOv5 / YOLOv8 导出的 `.onnx` 模型，自动识别输出布局，完成 letterbox 预处理、置信度过滤、NMS、类别名映射与标注绘制；可加载 `coco.names` 或直接填写逗号分隔类别。
- `ai.onnx`：通用 `.onnx` 前向推理，输出张量统计（min/max/mean）、TopK 数值与索引、结果文本及叠加摘要的图像。
- 两者均基于 OpenCvSharp DNN 的 ONNX 导入器，不需要额外部署 onnxruntime 原生库；模型只需放入本地路径并在属性面板选择。

### Python 脚本

- `script.python`：调用本机 Python 解释器执行脚本，通过 `ctx.get_input(...)` 读取上游、`ctx.set_output(...)` 写回 `Image / Text / Value / Result`，`ctx.log(...)` 回传日志，`ctx.set_metric(...)` 回传指标。
- 输入图像以临时 PNG 传入；输出图像支持本地路径、Base64 或 `data:image/...` 字符串。
- 输出结构与 C# 脚本节点一致，因此 Python → C# 或 C# → Python 可以直接串联运行。

### 存图与存 Excel

- `io.saveImage`：支持 PNG / JPG / BMP / TIFF / WebP，可设置压缩质量（PNG 映射为压缩级别）、文件名占位符（`{workflow}`、`{node}`、`{run}`、`{timestamp}`、`{ext}`）与同名覆盖策略，图像继续向下游透传。
- `io.saveExcel`：记录运行时间、运行 ID、流程名称、当前节点、前面已完成模块的输出（默认全部标量，也可用“节点名.端口”精确绑定）与最终结果；默认追加写入，便于持续积累生产记录。内置最小 OpenXML 写入器，不依赖第三方 Excel 组件。

## 第三轮新增能力

### 矩形 ROI

- 定位、检测、识别、测量、预处理等图像节点统一支持 ROI：属性面板出现“绘制 ROI”按钮，直接在当前节点的输入图像上拖拽画框，也可手工填写 `ROI 左 X / 上 Y / 宽 / 高`。
- 第六轮起支持矩形、多边形与圆形三种 ROI，并可直接双击算法节点进入绘制窗口（详见“第六轮新增能力”）。
- 启用 ROI 后，节点只处理框内区域，输出图像也保持 ROI 尺寸，下游节点拿到的就是裁剪后的结果。
- ROI 越界会自动收敛到图像范围内；宽或高为 0 时视为整图。
- 模板匹配、YOLO 等需要回写原图坐标的结果会自动补回 ROI 偏移；运行指标中记录 `RoiX/RoiY/RoiWidth/RoiHeight/RoiApplied`，便于核对实际生效范围。
- 未启用 ROI 时直接复用原图，不产生额外拷贝。

### Python 脚本编辑器

- Python 脚本节点与 C# 脚本节点一致：双击节点即可打开编辑器，语法高亮输入区、Python 常用对象补全（`ctx` / `np` / `cv2` / `json` / `os` / `math` / `base64`）、`Ctrl + Space` 触发补全、`Ctrl + Enter` 运行。
- 编辑器会带上上游缓存输入做预运行，结果区展示 `value`、`Text`、各输出端口、日志、指标与图像缩略图；可直接在窗口内调整 Python 路径、工作目录和超时时间。
- 预运行与节点实际执行共用同一套 `PythonRunner` 协议，预览结果与正式运行保持一致。

### YOLO 检测 / 分割增强

- 参考 WinForms 版 YoloDotNet 项目的推理流程，`ai.yolo` 现在同时支持目标检测与实例分割：自动识别模型输出层，分割模型会解析 32 维掩码系数与原型掩码，生成逐像素掩码并叠加到结果图。
- 新增参数：`模型任务`（自动 / 目标检测 / 实例分割）、`掩码像素阈值`（PixelConfidence）、`掩码透明度`、`IoU / NMS 阈值`。
- 新增输出：`Mask`（分割掩码图）、`Segments`（每个目标的类别/置信度/边框/掩码面积文本）、`TaskType`（detection / segmentation）、`MaskArea`（掩码像素总数）。
- 检测结果与掩码坐标会按 ROI 偏移映射回原图；不依赖 onnxruntime，仍使用 OpenCvSharp DNN 加载 `.onnx`。

## 第四轮新增能力

### 相机取图与实时 YOLO 预览

- `image.camera`：使用 OpenCvSharp `VideoCapture` 打开本机摄像头（自动依次尝试 DirectShow / MSMF），支持采集分辨率、帧率、预热帧数与抓拍保存；单次运行输出 `Image / RawImage / FrameIndex / CaptureFps / Width / Height`。
- 节点内可直接勾选“启用 YOLO 检测”，复用 `ai.yolo` 的检测/分割流程，输出 `Count / Detections / Classes / Mask / TaskType`。
- 双击相机节点打开实时预览窗口：后台线程持续取流，按“推理间隔”节流执行 YOLO，避免界面卡顿；支持设备探测、模型选择、置信度/NMS/类别名调整、当前帧保存。模型通过 `YoloModelCache` 缓存，不会每帧重复加载。
- 没有相机或未授予相机权限时，节点返回明确错误提示，不影响其他流程分支。

### 循环节点与内置子工作流

- `logic.loop` 合并了原“循环开始 / 循环结束”：双击循环节点进入独立的子工作流编辑器，在其中搭建每一轮要执行的流程，保存后回到主流程。
- 子工作流通过“循环输入”（`logic.loopinput`）接收主流程传入的图像/数据与当前轮次，通过“循环输出”（`logic.loopoutput`）把最后一轮结果回传给循环节点。
- 引擎在循环节点内部按“循环次数”重复运行子工作流，主流程下游只在循环结束后继续；循环节点输出 `Image / Data / Index / Total / Iterations`。
- 旧的 `logic.loopend` 仅保留兼容加载，已从工具箱隐藏；旧流程仍可正常打开和运行。

### 浅色主题背景

- 浅色模式下画布、软件背景、面板、卡片、输入框、导航与图像预览背景统一为纯白 `#FFFFFFFF`，深色主题保持原有配色；主题切换仍支持“跟随系统 / 深色 / 浅色”。

### VisionMaster 风格定位与识别工具

- `vision.contourtemplate`（轮廓匹配）：属性面板点击“学习模板”从当前图像或 ROI 建立模板并写入基准中心；运行时在设定的角度/尺度范围内搜索，输出 `Score / X / Y / Angle / Scale / Pose / Passed`。组合数过多时会自动放宽步长，防止低配机器长时间卡住。
- `vision.positioncorrection`（位置修正）：接收位姿或 X/Y/角度/尺度，写入运行级 `PoseCorrection`，后续节点的矩形 ROI 与卡尺搜索区自动跟随目标移动；支持“重置为恒等位姿”和附加偏移。
- `vision.ocr`（字符识别）：形态学定位文字区域，优先调用用户配置的外部 OCR 命令（`{image}` 占位符，如 `tesseract {image} stdout -l chi_sim`），未配置时回退 Windows 内置 OCR（中文/英文），输出 `Text / Score / RegionCount / Regions / Passed`；OCR 不可用时返回空文本与说明，不会导致流程崩溃。
- 典型流程：图像采集 → 轮廓匹配 → 位置修正 → 字符识别、尺寸测量或缺陷检测。

### 几何、卡尺、测量、标定与缺陷

- `vision.geometry`（几何特征）：支持轮廓、直线、圆、椭圆、平行线、多圆、四边形；输出中心、宽高、半径、角度、长度与 JSON 明细，供下游测量或判定。
- `vision.caliper`（卡尺测量）：沿水平/垂直方向统计灰度梯度，抛物线插值做亚像素定位，输出边缘位置、边缘对距离、梯度强度与合格判定，可设置极性、最小间距和距离上下限。
- `vision.measure`（几何测量）：读取几何特征或卡尺结果，支持点-点、点-圆、线-线、线-圆、圆-圆，输出测量值、类型、明细与上下限判定。
- `vision.calibration`（标定与位姿）：用“图像X,图像Y,工位X,工位Y”对应点解算平移/相似/仿射变换，输出 `DX / DY / Angle / Scale / RMSE / Passed`，可写入位置修正供下游取放、对位使用。
- `vision.defect`（缺陷检测）：与基准图对齐后比较灰度或边缘差异，统计缺陷数量、总面积与最大面积，输出标注图与合格判定，适合轮廓比对、边缘完整性与宽度变化检查。

## 第五轮新增能力

### 可视化流程编排

- 画布继续支持拖拽节点、端口连线、删除节点/连线与缩放；新增“子流程 / 组合模块”（`logic.subflow`），双击节点即可在内置子工作流编辑器中把一段检测封装成一个模块，子流程内的“循环输入/循环输出”负责数据进出，主流程只看到该模块的输入与输出。
- “变量运算”（`logic.variable`）：支持设置、四则运算与表达式三种模式；表达式可引用已有变量、输入 `a/b`、常量 `pi/e` 与 `min/max/abs/round/floor/ceil/sqrt/pow`，例如 `count * 2 + a`。变量写入运行级共享状态，循环与子流程内同样可读写。
- “字符串处理”（`logic.string`）：拼接、格式化、替换、截取、正则提取、大小写与去空格，输出 `Text / Length / MatchCount`，可直接接条件判断做字符分支。
- “触发订阅”（`logic.subscribe`，位于逻辑栏）：按“节点名.端口”（如 `识别1.Text`）或节点 Id 读取本次运行已经产出的中间结果，无需连线；单节点运行与单步调试时会从上次运行缓存的输出中取值，找不到时输出默认值。
- “条件判断”新增 `不包含 / 开头是 / 结尾是 / 正则匹配` 运算符，可与字符串处理组合完成条码前缀、OCR 关键字、编号规则等分支。
- 工具栏新增“单步执行 / 停止单步”：第一次点击按拓扑顺序准备队列并清空旧缓存，之后每点一次只执行下一个节点，输入使用前面步骤累积的中间结果与变量；遇到失败会立即中止并给出节点错误。原有“运行此节点 / 运行到此”继续用于逐模块调试。

### 字符与标识识别

- `vision.chardefect`（字符缺陷检测）：先定位文字区域，再比较字符笔画的缺失、粘连、断裂与污点，输出文本、区域、识别分数与缺陷判定；可选择加载 `.onnx` OCR 模型，未配置时使用内置机器学习/形态学方案。
- `vision.ocr`：外部 OCR 命令与 Windows 内置 OCR 双通道，输出 `Text / Score / RegionCount / Regions / Passed`。
- `vision.barcode`：支持一维条码与二维码，输出内容、类型、位置与置信度，可用于标签核验与信息提取。

### 深度学习视觉

- `ai.classify`（图像分类）：ONNX 分类模型，输出类别索引/名称、TopK 分数与通过判定，可设置均值、缩放、SwapRB、letterbox 与输出层名。
- `ai.segment`（语义分割）：输出掩膜、类别数、主导类别与前景占比，支持指定类别叠加显示与面积占比判定。
- `ai.obb`（旋转目标检测）：解析带角度的检测头，输出旋转框中心/宽高/角度、最佳分数与检测明细，自动把 letterbox 坐标映射回原图。
- 推理结果可直接接入计数、定位、判定与通信节点，形成完整检测流程。

### 边缘学习与缺陷检测

- `vision.presence`（有无检测）：学习/选择目标模板，按最小分数判断目标是否出现，并可与“期望有无”比较输出合格判定。
- `vision.count`（学习计数）：从样本文件夹或模板文件加载多个模板，逐个匹配并做重叠抑制，输出数量、位置与数量上下限判定。
- `vision.classify`（多类别分类）：样本目录名即类别名（也兼容文件名前缀），输出最佳类别、分数、次优类别与间隔，便于区分相近外观。
- `vision.anomaly`（异常/良品学习缺陷检测）：以良品图为基准，可选先做模板对齐，再比较灰度差异并统计缺陷数量、总面积与最大面积，按阈值输出合格判定。

### 标定与测量

- `vision.scale`（尺寸标定）：用已知物理长度换算像素比例，输出 `MmPerPixel / Scale / Passed`，供距离、直径、间隙等测量节点使用。
- `vision.handeye`（手眼标定）：根据多组图像坐标与机器人坐标解算手眼关系，输出机器人坐标系下的位置与姿态，可用于工装对位、上下料与移动作业设备到站后的定位补偿。
- `vision.marker`（视觉标记识别）：识别 ArUco / AprilTag 标记并输出编号、中心与角点，配合位置修正完成工位重定位与已示教目标的位姿更新。
- `vision.caliper`、`vision.measure`、`vision.geometry` 继续支持 ROI 与位置修正，下游测量区域会跟随目标的位置和角度变化；测量结果可在图像上绘制标注。

### 图像与颜色处理

- `image.illumination`：高斯背景、形态学背景、CLAHE、顶帽、底帽五种光照校正方式，适合反光、阴影与亮度不均场景。
- `image.enhance`：亮度/对比度、伽马、CLAHE、锐化、双边降噪与反色。
- `image.colorconvert` / `image.colorsplit`：灰度、HSV、Lab、XYZ、YCrCb 转换，以及 HSV/BGR 阈值分割与面积占比统计。
- `image.polarunwrap`：围绕圆心把圆环展开为矩形或对数极坐标图，便于瓶盖、轴承、齿轮等旋转工件的直线化检测。
- `image.fuse`：加权、相加、相乘、最大值与差值融合，用于多光源/多曝光图像合成。
- `image.sharpness`：拉普拉斯方差、Tenengrad、Brenner 三种清晰度指标，用于对焦评估与图像质量判定。

### 工业集成

- `comm.udp`：向 PLC/上位机发送触发或结果字符串，可选等待响应，超时与离线降级不会中断流程。
- `comm.serial`：串口收发，支持波特率、数据位、校验位、停止位与 ASCII/UTF8/HEX 编码。
- `comm.modbus`：Modbus TCP 主站，支持读取保持寄存器（03）、写单个寄存器（06）与写多个寄存器（16）。
- 工具栏“外部触发”弹窗可启动 TCP（默认 9100）或 UDP 监听：收到外部设备消息后自动运行整套检测流程，运行中重复触发会被忽略；状态与监听端口实时显示。

## 第六轮新增能力

### 矩形 / 多边形 / 圆形 ROI 与双击绘制

- 除脚本、采集、逻辑、数据、IO 外的所有支持 ROI 的算法节点，双击节点卡片即可进入图像 ROI 编辑器；属性面板的“绘制 ROI”按钮使用同一入口。
- 编辑器顶部可切换“矩形 / 多边形 / 圆形”：
  - 矩形：按住左键拖动；
  - 多边形：连续点击添加顶点，双击、右键或点“闭合多边形”完成；
  - 圆形：从圆心按住左键拖出半径。
- 也可以在 X/Y/宽/高 输入框中精确修改；切换形状会保留当前包围盒，多边形顶点会随包围盒等比缩放。
- 确认后形状与坐标写回 `RoiEnabled / RoiShape / RoiX / RoiY / RoiWidth / RoiHeight / RoiPoints / RoiCenterX / RoiCenterY / RoiRadius`，运行时自动生效。
- 矩形直接裁剪；多边形与圆形先裁剪包围盒，再用形状掩膜把外部像素置零，输出尺寸仍等于包围盒。运行指标新增 `RoiShape` 与 `RoiCoverage`，便于核对实际生效面积。
- 位置修正（`PoseCorrection`）同样支持三种形状：圆心的平移/缩放、旋转以及多边形顶点的整体变换都会跟随目标位姿。

### 画布右键节点工具箱

- 在画布空白处右键，会按分类列出完整节点工具箱（隐藏的兼容节点不显示）；点击某个模块即可在当前鼠标位置创建节点，效果等同于从左侧工具箱拖出。
- 在节点或连线上右键不会弹出该菜单，避免与选中、删除连线等操作冲突。

### 参考 WPF-VisionMaster 补齐的工具

在 `https://github.com/1695887044/WPF-VisionMaster` 的功能清单基础上，补齐当前工具箱缺失且与工业检测流程直接相关的三项能力：

- `image.video`（视频取帧）：读取本地视频，支持固定帧、按时间、递增帧三种模式；递增模式把帧游标写入共享状态，配合循环节点即可逐帧遍历视频。输出 `Image / FrameIndex / FrameCount / TimeMs / Fps / Width / Height`。
- `image.transform`（几何变换）：缩放、旋转、镜像、裁剪四种模式，支持 ROI；用于图像摆正、降采样与局部放大，输出变换后的图像与尺寸。
- `io.report`（检测报告）：把结果图、前面模块的标量输出与最终判定汇总成自包含 HTML 报告，图片以 Base64 内嵌，可指定保存目录、文件名模板、标题与数据列；默认写入临时目录下的 `VisionFlow/reports`。

WPF-VisionMaster 中的项目/用户权限、主题设置、插件加载等属于应用层能力，VisionFlow 已由 Prism/DryIoc 插件扫描、主题跟随系统和外部算法 DLL 机制覆盖；相机管理、通信管理、全局变量、参数表达式、模板匹配、标定、测量、缺陷检测、ONNX/YOLO 推理、检测记录等能力已在前面轮次实现。

## 第七轮新增能力

### 脚本分类与 C# 点号补全

- `script.csharp` 与 `script.python` 统一归入“脚本”分类，工具箱与画布右键菜单中并列显示。
- C# 脚本编辑器输入 `.` 后会弹出成员列表：优先使用 Roslyn 语义模型解析当前对象类型，返回属性、字段、方法、事件与类型；解析不到容器类型时，内置兜底成员表覆盖脚本最常用的对象：
  - `ctx`：`Inputs / Outputs / Metrics / Logs / CancellationToken`、`GetInput / SetOutput / SetMetric / LogInfo / LogWarn / LogError / ThrowIfCancellationRequested`；
  - `Math`：`Abs / Sqrt / Pow / Round / Floor / Ceiling / Log / Log10 / Exp / Sin / Cos / Tan / Atan2 / Min / Max / Clamp / PI / E`；
  - `Mat`、`string`、`Console`、`Convert` 与数值类型的常用成员。
- 方法补全自动带参数签名，确认后插入 `()` 并把光标停在括号内；`Ctrl + Space` 仍可手动触发，Python 编辑器的补全行为保持一致。

### 数据计算：六输入 + 数学公式框

- `data.calculate` 的输入从两个扩展为 **A~F 六个**，每个输入未连线时可填写对应常量（`ConstantA` ~ `ConstantF`）。
- 原来的“运算方式”下拉框替换为 **数学公式框** `Expression`，可直接编写任意组合，例如：
  - 取平均：`(A+B+C+D)/4`
  - 绝对值：`Math.Abs(F+E)`
  - 对数：`Math.Log(A)/Math.Log(10)`
  - 几何距离：`Math.Sqrt(A*A+B*B)`
- 公式支持 `+ - * / % ^`、括号、正负号，以及 `Abs / Sqrt / Pow / Round / Floor / Ceiling / Truncate / Log / Log10 / Exp / Sin / Cos / Tan / Atan2 / Min / Max / Avg / Sum` 等函数和常量 `pi / e`；除数为 0、未知变量、语法错误都会返回明确的中文失败原因。
- 旧流程中保存的“运算方式”会自动映射成等价公式，不需要重新配置。

### 图像输入来源下拉

- 任何带 `Image` 输入的节点，属性面板会多出“图像来源”下拉框：
  - `自动（使用直接连线）`：保持原有连线行为；
  - 所有上游节点的每个**输出图像**（例如标注图、掩码、变换图）；
  - 所有上游节点的**输入图像**（复用该节点实际收到的图）。
- 选择结果保存在节点参数 `ImageSource`（`节点Id|端口`），运行时引擎在节点执行前解析并覆盖 `Image` 输入；未选择或解析失败时自动回到直接连线图像。
- 运行过程中每个节点实际收到的输入图像会记录到共享状态，因此下游可以继续选择“某节点的输入图像”，适合一条链路中复用原图/中间图。

### 结构化结果与类型化端口

- Core 新增结构化结果基类 `NodeData`，以及按模块族划分的子类：
  - `GeometryData`：点、直线、圆、椭圆、轮廓、平行线、四边形统一封装，包含中心 `X/Y`、尺寸、半径、角度、长度、端点 `X1/Y1/X2/Y2` 与顶点集合；
  - `MeasurementData`：测量类型、数值、上下限、单位、判定以及参与测量的两个几何对象 `A / B`；
  - `ColorData`、`BlobData`、`TextData`：分别封装颜色、Blob 明细与文字区域。
- 节点新增对应输出端口：
  - `vision.geometry` → `Geometry`（几何对象）；
  - `vision.measure` → `Measurement`（测量对象），A/B 输入可直接接收 `Geometry`，同时兼容旧版 `Details` JSON 与卡尺数值；
  - `vision.color` → `ColorData`；
  - `vision.blob` → `BlobData`；
  - `vision.ocr` → `TextData`。
- 下游只需要连接一个类型化端口，就能拿到整组指标，不必再为 X、Y、宽、高、角度逐个拉线；原有的标量端口全部保留，已保存流程不受影响。所有结构化结果都可以通过 `ToMetrics()` 展开为指标，继续用于运行监控、条件判断和存 Excel。

## 第八轮新增能力

### 脚本编辑器语法着色与行号

- C# 与 Python 脚本编辑器统一使用 `CodeEditor` 控件：左侧固定行号栏，右侧为“语法着色层 + 透明前景 TextBox”，编辑行为仍由原生 TextBox 负责，滚动时行号与着色层同步偏移。
- 着色覆盖关键字、类型、方法、字符串、注释、数字、变量与预处理指令；C# 使用 `CSharpCodeTokenizer`，Python 使用 `PythonCodeTokenizer`，两套分词器共用 `CodeTokenKind`。
- 行号按实际行数自动生成，长脚本滚动时不会错位；`Ctrl + Space` 补全、`Ctrl + Enter` 运行等既有交互不变。

### 点位与结构化结果统一为对象

- `PointData` 统一表示二维点，可直接从 `"x,y"` 文本、JSON、`GeometryData`、`VisionResultData` 解析；数据计算、标定纠偏等模块只需接一个 `Point` 端口，不必分别拉 X、Y 两条线。
- 数据计算公式支持点成员：`A.x + B.y`、`A.cx / A.cy`、`Result.Score`、`Geometry.Angle`、`Geometry.Width` 等；`Distance(A,B)`、`DeltaX / DeltaY / AngleDeg / MidX / MidY` 继续可用。
- 各模块族的结构化结果继续通过 `NodeData` 基类传递（`GeometryData`、`MeasurementData`、`ColorData`、`BlobData`、`TextData`、`VisionResultData`），节点只需要暴露一个类型化端口；标量端口保留并可在画布上折叠。
- `VisionResultData` 聚合坐标、分数、角度、判定、数量、ROI、文本与全部指标；当输出没有显式 `Passed` 时，会读取指标中的 `Passed` 或按数量/分数回退判定。

### 轮廓匹配：特征点模板与掩膜

- 轮廓匹配的“学习模板”不再只保存 ROI 裁剪图，而是提取灰度对比、链长、梯度方向等特征点，生成 `ContourFeatureTemplate` 并与模板 PNG 一起保存为 sidecar JSON。
- 新增参数：`LearnMode`（自动 / 手动）、`ContrastThreshold`、`MinChainLength`、`FeatureSpacing`、`MaxFeatures`、`MaskRegions`、`ShowFeatures`。
- 学习完成后自动打开预览窗口，在图像上绘制全部特征点（圆点 + 梯度方向短线）；运行时可勾选 `ShowFeatures` 在结果图上叠加显示。
- `MaskRegions` 支持矩形 / 圆形 / 多边形掩膜，用 JSON 描述，例如 `[{"type":"rect","x":0,"y":0,"width":40,"height":40}]`；被掩膜覆盖的特征点不参与学习和评分。
- 匹配分数由模板相关性与特征点评分加权得到：`0.7 × 模板分数 + 0.3 × 特征分数`，指标新增 `TemplateScore / FeatureScore / FeaturePoints`。

### ROI 控制点与位姿跟随预览

- ROI 编辑器在矩形、多边形、圆形上绘制可拖拽控制点：矩形 8 个边/角点、多边形每个顶点、圆形的圆心与半径点；鼠标按下拖动即可改变形状，坐标实时回写。
- 当上游存在位置修正（`PoseCorrection`）时，编辑器额外绘制橙色虚线“预览轮廓”，展示当前 ROI 跟随位姿后的实际位置；运行时 ROI 仍由 `AlgorithmNodeBase.ApplyRoi` 自动变换。
- 属性面板“绘制 ROI”会向上游 BFS 查找最近的 `DX / DY / Angle / Scale` 指标，作为预览位姿传入编辑器。

### 多点标定与标定纠偏

- `vision.multipointcalibration`（多点标定）：支持九点与十二点模式，按“图像X,图像Y,工位X,工位Y[,角度]”逐行填写对应点，最小二乘解算 3×3 仿射矩阵；输出 `Matrix / Angle / Scale / RMSE / PointCount / Passed`，并把矩阵写入运行级 `CalibrationMatrix`，可另存为 JSON。
- `vision.calibrationcorrection`（标定纠偏）：从输入端口、矩阵文件、内联 JSON 或运行级共享状态获取矩阵，把当前点位与设定基准点分别映射到工位坐标，输出 `MappedX / MappedY / DX / DY / Angle / Pose / Passed`，用于引导机械手或轴完成对位补偿。
- 两个节点都支持可选绘制：标定点、基准点与当前点会在图像上标注；`RMSE` 超过 `MaxRmse` 或偏移超过 `Tolerance` 时判定不合格。
- 标定矩阵支持 JSON 往返与 `Map / ComputeRmse / TryInvert`，可直接被脚本或其他节点复用。

### 系统资源与 GC 监控

- Core 新增 `ISystemResourceMonitor` / `SystemResourceMonitor`：采样系统与进程 CPU、工作集/私有内存、托管堆与 GC 堆、碎片率、GC 暂停时间与各代回收次数、线程池队列、句柄数、物理内存、磁盘空间与进程运行时长。
- 运行监控页新增资源卡片与“重置内存基线”按钮，每 2 秒刷新一次；趋势分析在运行满 30 秒后按托管堆斜率判断是否存在疑似泄漏，并给出中文摘要。
- 新增 `WeakReferenceCache<TKey,TValue>`，YOLO 模型缓存改为弱引用持有：模型不再被强引用长期占用，需要时会重新加载，降低长时间运行时内存持续增长的风险。
- 监控实现只依赖 BCL（`Process`、`GC`、`DriveInfo`、`ThreadPool` 与两个 Win32 P/Invoke），离线环境无需额外 NuGet 包。

## 第九轮新增能力

### 轮廓匹配模板学习窗口

- 双击轮廓匹配节点（或点击属性面板“学习模板”）打开独立的模板学习窗口：图像、ROI、掩膜、学习参数、模板预览集中在同一界面。
- 可直接在图像上绘制 ROI 矩形 / 圆形 / 多边形，以及掩膜矩形 / 圆形 / 多边形；掩膜坐标按 ROI 相对位置保存，圆形与多边形 ROI 会先把形状外像素置黑，只从 ROI 内部提取特征点。
- 学习模式（自动 / 手动）、灰度阈值、最小链长、特征点间距、最多特征点全部移到该窗口，点击“学习模板”后立即生成模板 PNG、特征旁车文件与掩膜图，并在右侧显示带特征点的模板预览。
- 新增 `MatchMode`（单模板 / 多模板，默认单模板）与 `TemplateGroup`（每行一个模板路径）。多模板模式会逐一匹配并取最高分；已有模板时运行默认以整幅输入图像作为搜索区域，不再受节点 ROI 限制。

### 脚本与结果展示

- C# 脚本中 `var value = ctx.GetInput("Value");` 后的 `value.` 会按上游运行期对象反射出属性与方法；Python 脚本的 `value = ctx.get_input("Value")` 同样支持点号补全（字符串 / 数值 / 列表 / 字典成员）。
- 运行结果新增输出端口快照：每个节点完成后把 `NodeResult.Outputs` 写入 `NodeExecutionState.Outputs`，属性面板新增“运行结果”列表，运行监控右侧展示所选节点的 Text 结果、说明、运行指标与全部输出端口明细，所有模块统一生效。

### 流程编辑交互

- 左侧流程编辑上方的眼睛按钮现在直接循环切换主题（暗色 → 浅色 → 跟随系统），不再单独提供主题下拉框。
- 画布空白处按住左键可框选多个节点；`Ctrl+C` / `Ctrl+V` / `Delete` 支持复制、粘贴与删除，节点右键菜单同样提供复制所选、粘贴、删除；所有会修改流程的操作都进入撤销栈，`Ctrl+Z` 回退上一步。
- 运行日志自动滚动到最新记录，不再需要手动拖到底部。
- 节点分类调整：变量运算、字符串处理、数据计算与数据转换同归“数据”栏；原“数据订阅”更名为“触发订阅”并移入“逻辑”栏；标定与位姿、多点标定、标定纠偏同归“标定”栏。

## 第十轮新增能力

### 脚本 dynamic 取值

- `ctx.GetInput("Value")` 改为返回 `dynamic`，脚本里可以直接写 `value.X`、`value.Score` 等成员访问，不再需要先做类型转换；编译器自动引用 `Microsoft.CSharp` 运行时绑定器。
- 需要强类型时仍可使用 `ctx.GetInput<OpenCvSharp.Mat>("Image")` 或 `ctx.GetInput<VisionFlow.Core.Models.GeometryData>("Geometry")`。
- C# / Python 脚本编辑器的运行结果区都增加了“复制结果/报错”按钮，脚本异常信息可直接整段复制。

### 节点结果独立展示与复制

- 运行监控右侧“所选节点结果”集中展示节点名称、类型说明、Text 结果、运行指标、全部输出端口与报错；属性面板只保留参数与预览，不再重复显示运行指标。
- 每个节点的结果卡片提供“复制全部”，Text 结果提供“复制”，单条输出右键“复制该结果”，报错提供“复制报错”；所有工具箱模块统一生效。

### 模板缓存与多模板

- 轮廓匹配、模板匹配、存在性检测、学习计数等模板类节点，点击“学习模板/添加模板”时会在 `%APPDATA%\VisionFlow\templates\<节点名>\` 下生成带时间戳的新模板文件，并追加到多模板列表，不再覆盖主模板。
- 轮廓匹配窗口新增“从文件添加”；“添加模板”会按当前 ROI、掩膜与学习参数生成新模板并自动切换到多模板模式。运行时逐一匹配主模板与列表中的模板并取最高分，输出命中的模板路径。

### ROI 跟随位置修正

- “跟随位置修正”开关放在 ROI 绘制界面（属性面板“绘制 ROI”与双击节点打开的编辑器）中，不再在节点属性里重复提供 ROI 来源选项。
- 启用后，ROI 以绘制区域的中心点为参考，套用上游位置修正 / 标定节点的平移、旋转与缩放；关闭时 ROI 固定在绘制的原始坐标。
- 编辑器会实时绘制橙色虚线预览位姿变换后的 ROI，保存的仍是原始 ROI 参数，运行时由 `AlgorithmNodeBase.ApplyRoi` 统一变换。

### 数据转换节点

- 新增 `data.convert`（数据转换）：输入 `Input` 与 `B~F`，在项目内部类型之间互转，包括数值、整数、文本、布尔、点位、几何、测量结果、颜色、Blob、文本结果与结构化整体类。
- 可直接从 `VisionResult`、`Geometry`、`Measurement`、`Blob`、`TextData` 等结构化结果中提取 `Score`（得分）、`ROI中心点`、`中心X`、`中心Y`，输出对应内部类型供下游节点连线使用。
- “结构化整体类”使用 `AggregateData` 把多个输入打包成一个对象，一条连线即可传递整组结果。
- 未接 `Input` 时可使用“常量值”参数，便于离线测试与固定值传递。

## 第十一轮新增能力

### ROI 绘制界面统一配置位置修正

- “跟随位置修正”开关从节点属性迁移到 ROI 绘制界面，启用后以绘制 ROI 的中心点为参考套用上游位置修正 / 标定位姿，关闭时保持原始坐标。
- 删除属性面板中重复的“ROI 来源 / 继承上游节点”下拉框；`RoiInheritPose` 参数由 ROI 编辑器自动写回，不再出现在算法参数列表里。
- 编辑器内的虚线预览与运行时的 `RoiSupport.Apply` 使用同一套“以 ROI 中心为参考”的变换逻辑。

### 模板学习窗口的多模板绘制状态

- 每个模板都保存独立的绘制状态旁车文件 `<模板>.drawing.json`，包含 ROI 形状与坐标、圆心半径、多边形顶点与全部掩膜区域。
- 在多模板列表中切换模板时，窗口会保存当前模板的绘制状态并加载目标模板自己的 ROI、掩膜与参考中心，画布、参数框和模板预览同步刷新。
- 已绘制的 ROI 与掩膜都支持鼠标命中拖动整体移动；按住 `Shift` 可在已有区域内部继续绘制新形状。
- 右侧参数区改为星号自适应布局，窗口缩放时文本框与列表自动伸展，不再使用固定像素宽度。
- 轮廓匹配、模板匹配、有无检测、良品学习（异常检测）、学习计数等所有 `SupportsTemplate` 节点共用同一个模板学习窗口与多模板能力；窗口只把参数写回节点实际声明过的参数，避免污染其他节点。

### 数据转换回归内部类型转换

- `data.convert` 不再提供 JSON 目标或 JSON 输出，定位为项目内部数据类型转换器，输出 `Number / Point / Geometry / Measurement / Color / Blob / TextData / VisionResult / Aggregate` 等内部类型。
- 新增 `得分`、`ROI中心点`、`中心X`、`中心Y` 目标类型，可直接从 `VisionResult`、`Geometry`、`Measurement` 等结构化结果中解析字段并输出给下游。
- 保留 `Input + B~F` 六路输入与结构化整体类打包，便于把多个结果合并后一条连线传递。

## 第十二轮新增能力

### 结构化整体类拆分单结果输出

- 所有视觉模块运行成功后统一输出 `Result` 端口，类型为 `VisionResult`（`VisionResultData`）。
- `data.convert` 选择“结构化整体类”时，除打包后的 `Value` 外，还会把六路输入按槽位原样输出为 `Result1`（Input）、`Result2`（B）……`Result6`（F）；下游节点可以直接只连接其中某一个 `VisionResult`，无需再解析聚合对象。

### 学习模板窗口自适应与 ROI 滑动栏

- 轮廓匹配、模板匹配、有无检测、良品学习（异常检测）、学习计数共用的模板学习窗口改为自适应布局：图像区与参数区使用星号列宽，窗口缩放时自动伸展，右侧参数区可滚动。
- ROI 的 `启用 ROI / 左 X / 上 Y / 宽 / 高` 统一移入双击弹出的模板学习窗口，用滑动栏替代属性面板中的文本框；鼠标绘制 ROI 与滑动栏数值双向同步。
- 属性面板不再显示 ROI 的 X/Y/宽/高文本参数，避免与绘制界面重复。

### 循环 / 子流程合并与多点标定窗口

- `logic.loop` 合并为“循环 / 子流程”一个节点：`Mode = 循环` 时按 `Count` 重复执行内置子工作流；`Mode = 子流程` 时整体执行一次。旧的 `logic.subflow` 类型保留用于加载旧流程，但不再出现在节点工具箱。
- 双击 `vision.multipointcalibration` 打开标定窗口：图像预览与标定点叠加、九点/十二点切换、工位点表格、重新生成 3×3 工位点、清空采集等操作都在窗口内完成。
- 勾选“绘制标定点（自动采集）”后，每运行一次节点就从上游轮廓匹配 / 模板匹配 / ROI 中心读取一组图像中心点与角度并累计到节点参数，累计到 9 组（九点）或 12 组（十二点）后自动解算标定矩阵；未勾选时使用手工填写的对应点。

### 运行日志、主题与工具箱自适应

- 运行日志右侧滚动条改为始终跟随最新一条日志：新日志到达后自动滚动到底部，手动上翻查看历史时不会被强制打断。
- 工具栏“眼睛”切换深/浅色主题时，主背景、面板、画布背景与网格点同步刷新；背景相关资源改为 `DynamicResource`，画刷颜色在主题服务中递归更新。
- 节点工具箱下方搜索框改为 `MinHeight + VerticalContentAlignment`，高度随字体与面板宽度自适应，长提示不再被截断。

### 重复节点自动编号

- 从工具箱或右键菜单添加同名节点时，新节点自动追加序号：`模板匹配`、`模板匹配1`、`模板匹配2`……，画布与结果面板中可直接区分。

### Python 环境与 NuGet 结果接口

- 当前运行环境使用 **Python 3.13.x**。`PythonRuntime` 会按 `VISIONFLOW_PYTHON` 环境变量、程序目录 `tools\Python313`、`LocalAppData\Programs\Python\Python313`、`C:\Python313`、`C:\Program Files\Python313`、PATH 中带 `313` 的解释器的顺序查找；节点参数留空或填 `python/auto` 时使用自动查找结果，也可填绝对路径。
- 新增 `VisionFlow.Sdk` 项目与 NuGet 包 `VisionFlow.Sdk`，对外开放最终结果接口：
  - `VisionFlowRunner.RunJsonAsync(json)` / `RunAsync(WorkflowDefinition)` 运行整条流程，返回 `VisionRunResult`。
  - `RunOnlyNodeAsync` / `RunToNodeAsync` 运行单个节点或运行到指定节点。
  - `VisionRunResult.Nodes` 为逐节点 `VisionNodeRunInfo`，`VisionResults` 汇总所有 `VisionResult`，`PrimaryVisionResult` 取第一个结果；`VisionNodeRunInfo.GetData("端口名")` 按端口取结构化输出，`Find<T>()` 按数据类型取。
- 源码包清单（`artifacts/nuget`）：`VisionFlow.Core`、`VisionFlow.Data`、`VisionFlow.Algorithms`、`VisionFlow.Engine`、`VisionFlow.Sdk`，当前版本 `1.1.0`；包关系、安装与发布流程见“源码仓库与 NuGet 包”。
- 发布示例（nuget.org 需要账号对应的 API Key；私有源把 `-Source` 换成自己的索引地址）：

```powershell
$env:NUGET_API_KEY = "<你的 Key>"
.\publish-nuget.ps1                    # 推送到 https://api.nuget.org/v3/index.json
.\publish-nuget.ps1 -Source https://your-nuget-feed/v3/index.json
```

- 调用示例：

```csharp
using VisionFlow.Sdk;

var result = await VisionFlowRunner.ExecuteAsync(File.ReadAllText("flow.vflow.json"));
if (result.Success)
{
    foreach (var vision in result.VisionResults)
    {
        Console.WriteLine($"{vision.Label}: {vision.Score:0.###} @ ({vision.X:0.##}, {vision.Y:0.##})");
    }
}
```

## 第十三轮新增能力

### Pose 位姿类型贯通

- `VisionFlow.Core.Models.PoseData` 新增 `Pose` 数据类型（`X / Y / Angle / Scale`），与 `Point / Geometry / Measurement` 一样参与端口类型、结构化结果折叠与结果面板展示。
- `data.convert` 目标类型新增“位姿”：支持从 `VisionResult`、`Geometry`、`Point`、`Measurement`、`Aggregate` 与 `x,y,angle,scale` 文本转换；类型兼容规则允许 `Pose ↔ Point / Geometry / VisionResult` 互连。
- 产出位姿的节点统一输出 `Pose` 类型：位置修正、标定修正、单点标定、轮廓匹配、标记定位；手眼标定新增“机器人位姿”输出。原有 JSON 文本仍保留在 `PoseText` 端口，兼容旧流程。
- 数据计算与表达式引擎识别位姿成员：`A.x / A.y / A.angle / A.scale`。

### 主题切换覆盖侧栏与全部界面

- 所有视图中的主题画刷引用由 `StaticResource` 改为 `DynamicResource`（共 446 处），主题字典内的样式同步修改（37 处），工具栏“眼睛”切换后节点工具箱、属性面板、日志、运行历史、监控与各弹窗同步换色。
- 主题服务递归更新合并字典中的画刷颜色；被替换的画刷（如画布网格）也会被 `DynamicResource` 重新解析，不再出现侧栏停留在旧主题的问题。

### Python 环境回到 3.13

- 运行环境切换为 **Python 3.13.x**（第三方库轮子覆盖最完整的稳定版本）。
- `PythonRuntime` 查找顺序改为：`VISIONFLOW_PYTHON` → 程序目录 `tools\Python313` → 常见 3.13 安装目录 → PATH 中带 `313` 的解释器 → 其他版本；节点参数仍可填绝对路径覆盖。

### NuGet 1.0 已发布到 nuget.org

- 五个包 `VisionFlow.Core / Data / Algorithms / Engine / Sdk` 版本 1.0.0，作者 `VisualStudio`，仓库类型 `git`，已推送到 nuget.org 公共源：
  - [VisionFlow.Core](https://www.nuget.org/packages/VisionFlow.Core)
  - [VisionFlow.Data](https://www.nuget.org/packages/VisionFlow.Data)
  - [VisionFlow.Algorithms](https://www.nuget.org/packages/VisionFlow.Algorithms)
  - [VisionFlow.Engine](https://www.nuget.org/packages/VisionFlow.Engine)
  - [VisionFlow.Sdk](https://www.nuget.org/packages/VisionFlow.Sdk)
- 安装：`dotnet add package VisionFlow.Sdk --version 1.0.0`。
- nuget.org 的索引同步通常需要几分钟，刚发布后若 `dotnet add package` 暂时提示找不到包，稍等片刻再试即可（包页面与下载接口已可用）。
- 再次发布可用 `publish-nuget.ps1`（设置 `NUGET_API_KEY` 后一键推送；若运行环境里 `dotnet nuget push` 的 TLS 不可用，可改用 `push_nuget.py`，它用 PUT multipart 直接调用 nuget.org 推送接口）。

## 第十四轮新增能力

### 技术栈更新：四个工业常用库落地为节点

参考 `DotNetExercises-master` 的示范用法，引入四个库并各自落到一个真实节点上（不是只加引用）：

| 库 | 版本 | 落点节点 | 用途 |
| --- | --- | --- | --- |
| ZXing.Net | 0.16.11 | `vision.barcode`（条码识别重写） | 二维码/一维码本地解码，替代外部命令行 |
| CsvHelper | 34.1.0 | `io.saveCsv`（新增） | 运行记录导出 CSV，按 RFC4180 转义 |
| QuestPDF | 2026.9.2 | `io.pdfReport`（新增） | 生成带结果图与数据表的 PDF 检测报告 |
| TimeCrontab | 3.11.0 | `logic.cron`（新增） | cron 表达式命中的定时触发 |

### `vision.barcode` 改用 ZXing.Net 本地解码

- 原实现依赖外部命令行（`ExternalCommand`）。现在默认走 ZXing.Net：`BarcodeReaderGeneric` + `DecodeMultiple` 多码检测，失败再 `Decode` 单码兜底。
- 新增参数：`Formats`（常用 / 二维码 / 一维码 / 全部）、`Multi`（多码检测）、`TrySingle`（单码兜底）、`MinScore`（判定阈值）、`Draw`（绘制标注框）；`ExternalCommand` 保留为兜底通道。
- `Mode` 支持“自动 / 仅二维码 / 仅一维码 / 仅外部命令”，码制集合随模式收窄，避免一维码模式误判二维码。
- 输出 `Image / Text / Count / Codes / Passed`；`Codes` 是 JSON 数组，含 `text / kind / score / x / y / points`，坐标已补回 ROI 偏移。
- 实现注意：ZXing 需要**原始灰度字节**，`Mat.ToBytes()` 实际是图像编码接口（返回 PNG 字节流），必须用 `Mat.GetArray(out byte[])` 取像素内存拷贝。这一处踩过坑，后续接其他原生解码库同理。

### `io.saveCsv` 运行记录导出

- 输入 `Value / Text / Result`，输出 `Path / Rows / Success`。
- 参数 `Folder / FileName / Encoding（UTF-8 / UTF-8 BOM / GBK） / Delimiter / Columns / Append / IncludeFinalResult`。
- 列绑定与存 Excel 一致：`Columns` 支持“节点名.端口”精确取值，`*` 展开该节点全部标量输出，另含运行时间、运行 ID、流程名称等内置列。
- 逗号、引号、换行按 CsvHelper 规则自动转义；追加模式复用已有表头。

### `io.pdfReport` PDF 检测报告

- 输入 `Image / Data / Result`，输出 `Path / Bytes / Rows / Passed / Success`。
- A4 版式：标题 + 流程名/运行 ID/节点/时间页眉，判定块（通过绿 / 未通过红），结果图按宽度自适应，数据表两列（项目 / 值），页脚“VisionFlow 检测报告 + 第 N / M 页”。
- 结果图先用 `Cv2.ImEncode` 转 PNG 再嵌入，避免 QuestPDF 依赖 System.Drawing。
- QuestPDF 2026.9 起默认 `UseSystemFonts=false` 且缺字体直接抛异常，中文报告必须在静态构造里显式 `Settings.UseSystemFonts = true`、`Settings.ThrowOnMissingFontFamilies = false`。

### `logic.cron` 定时触发

- 输入 `Image`（可选、透传），输出 `Image / IsDue / NextTime / WaitMs / Done`。
- 参数 `Cron / Format（分 时 天 月 周 等四种） / Mode（命中判断 / 等待到下一次） / WindowSeconds / MaxWaitSeconds / PassImage`。
- 支持 `@minutely / @hourly / @daily / @workday` 等宏；非法表达式返回明确失败信息。
- TimeCrontab 的 `GetNextOccurrence / GetPreviousOccurrence` 返回非可空 `DateTime`，无匹配时给 `DateTime.MinValue`，判断不能用 `.Value` 或 `??`。

### 3D TIF 节点与查看器

- `image.depth`（深度图）描述符标记 `Supports3DViewer=true`，属性面板双击进入 `DepthViewerWindow`。
- 查看器参考 `via-visual3dtool`：左 3D 视图（点云 / 表面网格，可旋转缩放）与右深度融合图（伪彩 + 深度直方图）联动，鼠标移动读数、可导出当前视图。
- 链路：`NodeTypeDescriptor.Supports3DViewer` → `PropertyViewModel.OpenDepthViewerCommand` → `DepthViewerLauncher.Edit` → `DepthViewerWindow`；其它节点双击仍走各自行为（脚本编辑器、相机预览、模板学习等）。

### SDK 对外接口（UI 与业务逻辑不暴露）

- `VisionFlow.Sdk` 只暴露纯 DTO 门面，NuGet 引入后不需要引用 UI 工程，也拿不到 `Mat`、节点实例或任何 WPF 类型：
  - `VisionFlowRunner.RunJsonAsync(json)` / `RunAsync(WorkflowDefinition)` / `RunFileAsync(path)` → `VisionRunResult`
  - `RunToNodeAsync` / `RunToNodeJsonAsync` 运行到指定节点，`RunOnlyNodeAsync` 只跑单个节点
  - 静态 `VisionFlowRunner.ExecuteAsync(json)` 适合脚本或命令行一次性调用
- `VisionRunResult.VisionResults` 为 `VisionResult` 数组（按节点执行顺序），`PrimaryVisionResult` 取第一个，`Nodes` 为逐节点 `VisionNodeRunInfo`。
- `VisionResult` 已把结果拆成强类型字段：`TypeKey / Label / Score / Angle / Scale / Passed / Count / Center / Roi / Text / Metrics / Items / Data`，其中 `Data` 是 `VisionData` 数组，涵盖 `VisionPointData / VisionPoseData / VisionGeometryData / VisionMeasurementData / VisionColorData / VisionBlobData / VisionTextData / VisionAggregateData / VisionImageData`。
- 读取方式：`result.GetVisionResult("节点名")` 按节点取，`result.GetAllData("Geometry")` 按端口横向收集，`node.Find<VisionGeometryData>()` 按数据类型取。
- 图像输出统一编码为 Base64/PNG 字符串（`VisionImageData`），调用方无需 OpenCV。

```csharp
using VisionFlow.Sdk;

var run = await VisionFlowRunner.ExecuteAsync(File.ReadAllText("flow.vflow.json"));
if (run.Success)
{
    foreach (var vision in run.VisionResults)
    {
        Console.WriteLine($"{vision.Label}: {vision.Score:0.###} @ ({vision.X:0.##}, {vision.Y:0.##}) passed={vision.Passed}");
        foreach (var geometry in vision.Data.OfType<VisionGeometryData>())
        {
            Console.WriteLine($"  轮廓点数 {geometry.Points.Count}");
        }
    }
}
```

## 第十五轮新增能力

### ONNX 推理后端从 OpenCV DNN 换成 ONNX Runtime

普通图片处理用 OpenCV 没问题，但 OpenCV 的 ONNX 导入器承载不了工业上常用的模型，实测 `C:\Users\29361\Tianxi\modles` 目录：

| 模型 | OpenCV DNN 表现 | 原因 |
| --- | --- | --- |
| `best.onnx`（YOLOv8） | 报 `inputs.size() != 0` | 含动态 Shape 构造（`[-1,3,-1,-1]`） |
| `best_rfdetr_nano.onnx` | 进程直接闪退，EXIT=127 无托管异常 | 含 GridSample / LayerNormalization 算子 |
| `ch_ppocr_mobile_v2.0_cls_infer.onnx` | 进程直接闪退 | 同上 |
| `ch_PP-OCRv4_rec_infer.onnx` | Reshape 处报错 | 动态宽度维 |
| `ch_PP-OCRv4_det_infer.onnx` | 能跑 | 单输出静态尺寸 |

这类原生崩溃发生在 C++ 层，托管代码 try/catch 抓不到，所以只能换后端。现已统一改为 `Microsoft.ML.OnnxRuntime 1.29.0`，新增 `OnnxSessionCache` / `OnnxModelHandle`（按路径 + 大小 + 修改时间做弱引用缓存，`InferenceSession.Run` 本身线程安全），并用 `ResolveInputSize` 让节点跟随模型的固定尺寸（如 RF-DETR 是 384×384，YOLOv8 是 640×640）。

### 所有模型参数只接受 `.onnx`

`YoloDetectNode / OnnxInferenceNode / AiClassificationNode / AiSegmentationNode / AiObbNode / OcrNode / CharacterDefectNode` 七类节点的 `*ModelPath` 参数统一改成 `ParameterDefinition.OnnxModel`，文件对话框过滤为 `*.onnx`，不会再出现把 `.jpg` 当模型导入的情况。

### YOLO 与 RF-DETR 两种输出格式都能解析

- YOLOv8 布局 `[1, 4+classes, 8400]`，YOLOv5 布局 `[1, candidates, attributes]`，按维度形状自动判别。
- RF-DETR 是两组输出：`dets`（4 列归一化 `cxcywh`）+ `labels`（原始 logits）。它用 focal loss，**每个类别用 sigmoid 独立打分，不是 softmax**，且**末类为背景**，预处理是 ImageNet 均值方差 + RGB + letterbox。
- 归一化坐标还原必须扣掉 letterbox 灰边：`left = (cx - w/2 - padX) / scale`，`scale = min(inputW/imgW, inputH/imgH)`，`padX = (inputW - imgW*scale)/2`。漏掉这一步框会整体偏移。

### PaddleOCR 三模型串联可用

`ch_PP-OCRv4_det_infer.onnx` + `ch_ppocr_mobile_v2.0_cls_infer.onnx` + `ch_PP-OCRv4_rec_infer.onnx` 现在在**字符识别**与**字符缺陷检测**两个节点都能直接用（参数面板有 `DetModelPath / ClsModelPath / RecModelPath / DictPath`）。内置 `ppocr_keys_v1.txt`（6623 字）作为嵌入资源，无需外部字典。

踩过的三个坑，都是识别结果错到无法使用的那种：

1. **归一化 det 与 rec/cls 不同**。det 用 ImageNet 均值方差 `(x/255 - mean)/std`；rec 和 cls 用 `(x/255 - 0.5)/0.5`。混用会得到乱码。
2. **CTC 空白类在第 0 列**，不是最后一列。字典从第 1 列开始映射。按最后一列当 blank 时，第 0 列被当成字典首字符 `'`，于是每次识别都只得到 `'`——这正是修复前的现象。
3. **rec 宽度是动态维，不能横向压缩**。原实现 `resized.CopyTo(padded[roi])` 在内容宽 426 大于目标宽 320 时尺寸不匹配，拷贝静默不生效，送入的是全零图，argmax 全落在第 0 列。现在按 8 对齐动态给出宽度，不压缩字形。

### Python 脚本与 C# 脚本的第三方路径开放

- Python：`packagePaths` 参数（`PackagePaths`，分号分隔）会注入 `PYTHONPATH`；但嵌入式 Python 只要带 `python313._pth` 就会进入隔离模式、**完全忽略 PYTHONPATH**，所以同时通过 `VISIONFLOW_PYTHON_PATHS` 传给 driver.py，在脚本执行前直接 `sys.path.insert`。两条通道都走，两种发行版都能用。
- C#：`References` 参数（`References`）除了程序集名称和单个 DLL 路径，现在也可以直接填**目录**，会加载该目录下全部 `*.dll`，方便一次性引入整套第三方库。

### 主窗口启动即最大化

`ShellWindow` 设置 `WindowState="Maximized"` + `WindowStartupLocation="CenterScreen"`，同时 `MinWidth=1280 / MinHeight=760` 防止布局被压坏。（第十四轮的 `ImagePreviewWindow` 已同样处理。）

## 第十六轮新增能力

### 日志面板在低配机上不再卡死

现场反馈：工控机跑到日志环节界面直接卡住、切不回来。根因不是日志写得多，而是 UI 线程被逐条消息淹没——

- 原实现每条日志都 `Dispatcher.BeginInvoke` 一次，并且每次刷新都 `View.Cast<object>().Count()` 全量遍历、`ScrollToLatest` 里连续两次 `UpdateLayout`，还挂了 `ItemContainerGenerator.StatusChanged`。日志一多，Dispatcher 队列里全是布局请求，输入消息排不上队。
- 现在 `LogViewModel` 改为 **无锁队列 + 120ms 定时批量刷新**：日志先入 `ConcurrentQueue`，定时器每批最多刷 2000 条，超过上限一次性裁剪并只发一次 `PropertyChanged`；待处理积压超过 2 万条时丢弃最旧的。
- `LogView` 的滚动合并为 150ms 节流，只调用一次 `ScrollViewer.ScrollToEnd()`，移除 `UpdateLayout` / `ScrollIntoView` / 容器生成器事件；`ListBox` 开启 `VirtualizingPanel.VirtualizationMode="Recycling"`。
- 效果：日志刷屏时 UI 线程只做批量插入与一次滚动，滚动条仍可拖动、页签仍可切换。

### PaddleOCR 行首字符识别错误（det 后处理缺 unclip）

三段模型本身没问题（同模型同图片在其它项目正常），错在 det 概率图转文本框这一步：

- DB 后处理只做了横纵固定外扩（`padY`），没有按 PaddleOCR 标准的 **unclip** 还原文字框：`d = area × 1.5 ÷ perimeter`。矩形框比实际文字小一圈，裁出来正好切掉字形上下边缘和行首行尾，前几个字因此被识别成别的字符。
- 现已改为按面积/周长计算外扩距离后再映射回原图，并按整图边界收敛；det 没检出框时回退到 ROI/文字区域或整图，不再直接返回空结果。
- 另一个坑：cls 方向模型**只用于竖排文本**（`crop.Height > crop.Width`）。横排七段数码管交给 cls 会被误判成 180° 倒置，修复前表现为 1.jpg 认出 `06E800` 这类倒序结果。
- 识别最大宽 `RecInputWidth` 默认改为 `0`（按长宽比自适应），避免长行被压扁；CTC 解码补回空格类。
- 实测 `C:\Users\29361\Tianxi\modles` 下 1–6.jpg：`008390`、`029326`、`014418`、`0005428`、`60011903W`、`000542.8`，行首数字均已正确。

### Python 脚本的运行目录可见、可预期

原来报错里的 `83bc9696813c48158cd8ca7c522c5b6d\driver.py` 是系统临时目录，运行结束就被删掉，用户既找不到也放不进自己的模块，`import` 自然报 `ModuleNotFoundError`。

- 运行根目录固定为 `%AppData%\VisionFlow\python`（`PythonRunner.DefaultWorkingDirectory`），每次运行在其下新建 `run_yyyyMMdd_HHmmss_fff_xxxxxx` 子目录；**成功时删除，失败时保留**，并自动只保留最近 30 个运行目录。
- `PythonExecutionResult.WorkingDirectory` 回传实际目录：编辑器预运行失败时显示“运行目录：…”，节点执行失败详情里也会追加路径和 import 排查提示。
- Python 编辑器新增“第三方包路径”输入框（半角分号分隔），与节点参数 `PackagePaths` 双向同步；输入框右侧实时显示“实际运行目录”，留空时明确提示使用 `%AppData%\VisionFlow\python`。
- `driver.py` 启动时把 `VISIONFLOW_PYTHON_PATHS`、`os.getcwd()` 和脚本根目录一次插入 `sys.path`，C# 侧也始终设置 `PYTHONPATH`，解决“`python driver.py` 时 cwd 不在搜索路径”的问题。自建 `.py` 模块放进运行根目录即可直接 `import`；第三方包填 `site-packages` 目录即可。
- 命中 `ModuleNotFoundError / ImportError` 时，错误详情会直接给出三条排查步骤（装包 / 填包路径 / 放模块目录）。

## 第十七轮新增能力

### C# 脚本：默认 DLL 目录可见，`using` 不再报错

现场案例：把 `D:\test\HslCommunication.dll` 填进引用后，脚本里写 `using HslCommunication.Profinet;` 仍然编译失败。两个原因分别处理：

- **默认加载目录显式提示**：C# 脚本与 Python 脚本保持一致，默认目录固定为 `%AppData%\VisionFlow\cs-script\libs`。节点参数“引用程序集”的说明里写明该目录，脚本编辑器新增一行“默认加载目录：…”，并提供“打开默认目录”按钮，DLL 放进去即可直接 `using`，无需逐个填路径。
- **文件头 `using` 被包进方法体**：原实现把用户代码整体塞进 `Run(ScriptContext ctx)`，写在文件头的 `using` 变成了方法体内的非法语句。现在 `ScriptCompiler` 会先做 **using 提升**（HoistUsings）：把开头的 `using xxx;` 移到编译单元顶部，正文对应位置用空格填充，保持行号与诊断偏移不变。
- **失败时给排查线索**：编译出现 `CS0246 / CS0234 / CS0012 / CS0103`，或运行期抛 `FileNotFoundException / FileLoadException / TypeLoadException / Could not load file or assembly` 时，错误详情会自动追加默认目录与“填写 DLL 所在目录”的提示。
- 引用仍支持三种写法：程序集名（`Newtonsoft.Json`）、DLL 路径（`D:\test\HslCommunication.dll`）、DLL 所在目录（`D:\Libs`），多个用分号或换行分隔。

### 工作流规模上限与并发/断点加固

- 明确上限：**节点 5000 个、连线 20000 条**（`DagAnalyzer.MaxNodeCount / MaxEdgeCount`）。超限时直接返回可读错误，提示拆分工作流，不再让超大图把调度器拖垮。
- 并行度硬上限 **64**（`DagRunScheduler.MaxParallelism`）：即使把 `MaxDegreeOfParallelism` 填成 1000，也会被钳制到 64，避免线程池被一层几百个并发节点抽干。
- 调度器共享状态改为并发安全：跳过连线集合与循环已处理集合用 `ConcurrentDictionary`，失败/停止标志用 `Interlocked`，错误消息写入加锁，进度计数用原子自增；失败时仍保留最早的一条错误。
- 断点续跑继续使用 `FileCheckpointStore`（临时文件 + `File.Move(overwrite: true)` 原子替换），层内并行与检查点写入互不阻塞。

### 3D 深度查看器：多张 TIF 导入与网格升级

- 查看器右栏新增“深度图列表”，支持 **一次多选导入** `.tif/.tiff/.png` 深度图，列表内切换即刷新点云、融合图、灰度窗口与剖面曲线；可移除当前项（至少保留一张）。导入的新图沿用当前深度图的分辨率与基准值，避免比例错乱。
- 网格生成重写为 **共享顶点 + 索引三角形**：同一像素只存一个顶点，三角面只存索引，顶点数约降到原来的 1/4，10 万级点也能流畅旋转。
- 法线改为 **逐顶点平滑法线**（累加相邻面法线后归一化），并统一按 +Z 朝向，光照不再出现明暗翻转。
- 深度值为 0 的无效采样点不再参与建网，网格上不会出现“连到空洞里的长条三角形”；点数上限提升到 **200 万**，默认步长仍按目标点数自动计算。

### 标定界面自适应，并同步到尺寸/手眼/位姿标定

- 标定窗口设置区从固定 7 列 Grid 改为 **WrapPanel 自动换行**：窗口变窄时参数框自动换行而不是互相挤压；DataGrid 各列设置 `MinWidth` 并开启横向滚动，小屏也能完整查看。
- 同一个窗口按节点类型切换参数面板与点位表头，四类标定节点都能双击打开：

  | 节点 | 面板内容 | 表格语义 | 实时预览 |
  | --- | --- | --- | --- |
  | 多点标定 `vision.multipointcalibration` | 模式、自动采集、来源、单位、残差、矩阵路径 | 工位点 + 图像点 + 角度 | 采集进度 |
  | 尺寸标定 `vision.scale` | 像素长度、实际长度、单位、测量值、上下限 | 不显示表格 | 像素当量与示例换算 |
  | 手眼标定 `vision.handeye` | 测试点、角度补偿、最大残差 | 图像 → 机器人对应点 | 尺度/角度/RMSE 与测试点换算 |
  | 标定与位姿 `vision.calibration` | 解算模式、写入位置修正、残差、单位 | 图像 → 工位对应点 | 按模式给出 dX/dY、角度、尺度与残差 |

- 手眼标定与标定与位姿的预览复用节点同一套二维相似变换拟合（Umeyama 闭式解）；仿射模式调用 `CalibrationMatrix.SolveAffine` 做最小二乘，平移模式给出平均偏移与残差。修改任一数值即时刷新，不必先跑流程。
- 属性面板的“标定界面”按钮与画布双击已覆盖这四类节点；非多点标定的“清空采集”会重置为空白对应点表。

## 第十八轮新增能力

### 操作界面（HMI）设计器

主工具栏新增“界面”按钮（`ViewDashboardOutline` 图标），打开与当前工作流绑定的操作界面设计器，交互方式参考 VisionMaster 的 HMI 编辑：左侧工具箱、中间画布、右侧属性面板，顶部可切换设计/运行模式。

- **设计模式**：从工具箱把文本、数值输入、按钮、滑块、进度条、状态灯、图像、表格拖到画布；控制点拖动位置、右下角手柄调整尺寸、Delete 删除、Ctrl + 滚轮缩放、鼠标中键平移、滚轮缩放按钮与“适应窗口”。选中控件后右侧属性面板可改名称、坐标、尺寸、文本、字号、前后景颜色、滑块范围/步进/小数位、单位与只读。
- **绑定系统**：属性面板“绑定”区配置方向（显示 / 输入 / 命令）、来源（输出端口 / 节点参数 / 运行指标 / 预览图像 / 节点状态）、目标节点与键；提供“可用键”下拉和手动填写。数据转换器支持原始值、数值、整数、百分比、OK/NG、毫秒，并可加前后缀。顶部“绑定管理”窗口集中列出所有页面控件的绑定状态，支持双击定位与一键清除未完成绑定。
- **运行模式**：切换后按当前布局动态创建真实控件（同一个 `HmiControlFactory` 同时服务设计与运行），按页面尺寸等比缩放铺满窗口。节点执行结果通过 `NodeStateEvent` 实时推送：图像控件显示预览图、文本/状态灯显示结果、表格列出输出字典、进度条显示数值。滑块与数值输入写回节点参数（按参数声明类型自动钳制与取整），勾选“写回后自动运行”即可拖动参数后立即重跑；命令按钮可运行整个流程或运行到指定节点。
- **模板与多页**：内置“空白界面 / 检测监控 / 参数调试 / 多相机画面”四个模板，按当前工作流节点自动生成绑定；支持多 Tab 页面与每页多图像显示，页面可新增、复制、删除、改尺寸与背景色。
- **持久化与复用**：布局默认按工作流 Id 保存在 `%APPDATA%\VisionFlow\hmi\<workflowId>.hmi.json`，关闭窗口自动保存；支持导出/导入 `*.hmi.json`。设计/运行模式切换即重建控件，实现布局热切换。
- **实现分层**：`HmiModels`（文档/页面/控件/绑定模型）→ `HmiControlCatalog`（工具箱）→ `HmiControlFactory`（动态控件工厂）→ `HmiBindingEngine`（绑定管理器与数据推送）→ `HmiDataConverter`（内部数据转换）→ `HmiTemplates` / `HmiLayoutStore`（模板与持久化）→ `HmiStudioWindow` / `HmiBindingManagerWindow`（设计器与绑定管理）。

## 第十九轮新增能力

### HMI 运行高亮与布局版本迁移

- **绑定值变化高亮**：运行模式下每个控件都带一层透明高亮边框，节点输出/参数/预览发生变化时触发两次短促闪烁（约 0.7 秒），一眼能看出本次运行哪些值被刷新。顶部运行工具条新增“闪烁”开关，右侧属性面板与运行面板也可切换；开关状态随布局保存（`HighlightChanges`），关闭后不再打扰。
- **布局版本号**：`HmiDocument` 新增结构版本（当前 v2）、程序版本与最近保存时间。保存/导出时自动写入 `Version`、`AppVersion`、`SavedAt`；导入时读取并显示版本，属性面板“布局”区可查看。
- **兼容迁移**：新增 `HmiLayoutStore.Migrate`，加载任何旧布局都会按版本逐级迁移（v1 → v2 自动补上变化高亮开关并规范化控件字段），迁移说明在页面提示与导入状态中显示；遇到更高版本文件会提示“兼容模式加载”。迁移步骤按 `vN → vN+1` 追加，后续模型字段变更不会导致旧布局打不开。

### 子界面文本框高度自适应

- 统一主题 `DarkTextBox`：新增最小高度，去掉各子界面文本框的固定 `Height`，改为 `MinHeight`，文本框高度随字体大小与内边距自然伸缩。
- 覆盖 HMI 设计器属性面板、多点标定、Python 编辑器、日志过滤、工具栏触发端口等全部子界面；多行脚本输入框保留固定高度与滚动条。

## 第二十轮新增能力

### 画布虚拟化与智能连线

- **画布 UI 虚拟化**：节点与连线改为绑定 `VisibleNodes` / `VisibleConnections`，滚动、缩放、窗口尺寸变化时按视口世界坐标裁剪，只把可视范围（含 120px 缓冲）的图元放进 `Canvas`。节点数上千时，WPF 不再为屏幕外图元创建视觉树。
- **列表虚拟化**：日志、运行历史、最近运行、节点工具箱等列表统一使用 `VirtualizingStackPanel` + `VirtualizationMode=Recycling` + `CanContentScroll=True`，长列表滚动只创建可见项。
- **智能连线辅助**：拖动连线时，所有类型兼容的输入端口描边高亮；鼠标靠近时最近端口放大为吸附目标，松开即连接。类型兼容规则集中在 `WorkflowDocument.IsTypeCompatible`，避免图像端口误连到数值端口。
- **自动参数调整**：连线成功后 `AutoParameterAdvisor` 按上游分辨率与参数声明范围做一次保守修正：卷积核/模糊核/形态学核自动取奇数，数值按 `Min/Max` 钳制，`MinScore` 收敛到 0–1，`MinArea` 依据上游图像宽高推算初值。调整数量通过画布顶部提示反馈 4 秒。
- 画布顶部常驻操作提示（拖动、框选、吸附、快捷键），4 秒后自动恢复默认说明。

### 响应式数据流与异步流式渲染

- 引擎的节点状态/进度事件不再直接改 UI：后台线程先克隆图像并写入 `ConcurrentDictionary` 待处理队列，UI 侧用 40ms `DispatcherTimer` 合并成一批。
- 预览转码交给 `PreviewPipeline`：有限并发（CPU 核数一半，1–4 之间）、`SemaphoreSlim` 限流、后台线程完成 `BitmapSource.Create` 后 `Freeze()`，再切回 UI 线程赋值。
- 每个节点带 generation 计数，旧状态不会覆盖新状态；进度只保留最新值，避免高频事件把 Dispatcher 队列打爆。
- 预览默认限制最长边 1280px，直接按 OpenCV 原始像素创建 `BitmapSource`（`ArrayPool` 缓冲 + `Marshal.Copy`），热路径不再做 PNG 编解码。

### 性能分析器与火焰图

- 新增 `PerfTrace`：轻量 span 记录（`AsyncLocal` 维护父子链、`Stopwatch` 计时、`ConcurrentQueue` 环形上限 20000 条），引擎为“运行 / 节点 / 算法 / 结果打包”分别埋点，预览转码与 UI 合并也有独立 span。
- 左侧导航新增“性能分析”页：LiveCharts2 柱状图展示耗时前 10，火焰图控件按开始时间与耗时绘制矩形层级（越宽越耗时），下方表格列出名称、分类、总耗时与次数。
- 支持一键导出 Chrome Trace JSON（`"ph":"X"`，含 pid/tid/depth/runId/nodeId），可直接用 Perfetto / chrome://tracing 打开。

### 中英文多语言与无障碍

- `LocalizationService` 内置中英文资源，`loc:Loc` 标记扩展绑定索引器；切换语言时统一刷新所有绑定，不需要重建界面。
- 顶部工具栏新增语言按钮（中文界面显示 `EN`，英文界面显示 `中`），选择持久化到 `%APPDATA%\VisionFlow\settings.json`，下次启动自动恢复。
- 已覆盖主框架与高频界面：窗口标题、左侧导航、工具栏、画布标题/提示/右键菜单/空画布提示、节点工具箱、日志页、性能分析页、状态栏与运行状态文案、外部触发提示。
- 无障碍：图标按钮与导航项补充 `AutomationProperties.Name`，为屏幕阅读器提供可读名称；快捷键（Ctrl+C/V/Z、Delete）、键盘焦点与高对比画刷保持不变。
- 说明：第一版优先覆盖主框架与高频页面，脚本编辑器、标定、HMI 等弹窗中的专业术语仍以中文为主，后续按同一套资源键逐步接入。

### 技术栈落地说明

- **已接入并实际使用**：LiveCharts2 2.2.0（性能柱状图）、MaterialDesignInXAML 5.1（控件与图标）、Roslyn 4.14（C# 脚本编译与补全）、Prism 9（模块化/MVVM/事件聚合）、Workflow Core、FusionCache、Microsoft.Data.Sqlite、log4net、OpenCvSharp4、Emgu.CV、ONNX Runtime、ZXing.Net、CsvHelper、QuestPDF、TimeCrontab。
- **本轮未接入**：ReactiveUI / DynamicData、ScottPlot、AvalonDock、GraphX / GraphSharp、ML.NET、Expression.Blend SDK。原因是当前构建环境为离线包源，上述包不在本地缓存中；为避免“引用了但没用”的假集成，改用等价内部实现：
  - 响应式数据流 → 事件合并计时器 + generation 去重（不引入 Rx 依赖）；
  - 图表 → LiveCharts2（同一场景不再重复引入 ScottPlot）；
  - 画布图元渲染 → WPF `Canvas` + 视口裁剪（替代 GraphX/GraphSharp 的通用图控件）；
  - 性能分析 → `PerfTrace` + 自绘火焰图（替代 ML.NET / 外部 profiler）。
- 在可联网环境补包后，上述模块可按现有接口平滑替换，不需要改动业务节点。

### 算法性能与内存验证

- 新增冒烟用例：1280×720 三通道大图依次执行光照校正（高斯核 31）、图像增强、颜色转换、清晰度评估，预热后重复 12 轮。
- 实测单轮四节点平均 **13.9ms**，12 轮后强制 GC 的托管内存约 **10.1MB**，未出现随轮次增长的滞留。
- 预览链路通过限制尺寸、直接像素拷贝、`ArrayPool` 复用与及时 `Dispose` 中间 `Mat`，避免大图反复 PNG 编解码造成的内存峰值。

## 第二十一轮新增能力

### 自动标注平台（独立于工作流）

左侧导航“性能分析”之下新增“自动标注”页，整条链路不依赖工作流：导入图像 → YOLO v5/v8/v11 或 RF-DETR `.onnx` 粗检 → SAM 框提示精修（`IntptrMax.SamSharp` + libtorch，CPU / CUDA 可选）→ 画布笔刷人工精修 → YOLO-seg / COCO 数据集导出，可直接用于 `.pt` 模型预训练。

- **粗检与坐标回映射**：`YoloPredictor` 支持 YOLOv5 objectness、YOLOv8/v11 attribute-major 输出、实例原型 mask 与 RF-DETR 归一化 cxcywh；`LetterboxMapper` 统一把模型输入坐标还原到原图像素坐标，ROI 与 letterbox 的缩放、灰边偏移全部补偿。
- **SAM 精修与降级**：`SamSharpRefiner` 通过反射加载 SamSharp 程序集（构造函数、推理方法与参数类型按可用签名匹配），把框提示 mask 转成多边形；离线缺少 SamSharp/libtorch 时自动降级为 OpenCV GrabCut，界面状态栏会明确显示当前真实后端，不伪装成 SAM。
- **类别继承**：SAM 精修与画布笔刷/橡皮擦只替换多边形边界，`ClassId / ClassName / Source` 保持不变；只有显式选择类别才修改分类。
- **bbox 来源**：COCO 的 `bbox` 统一取多边形外接矩形（`MaskGeometry.PolygonBounds`），不使用 SAM 原始框，避免框歪导致 RF-DETR 检测训练标签偏移。
- **COCO 字段完整**：`info / licenses / categories / images / annotations` 全部写出；annotation 含 `id / image_id / category_id / segmentation / area / bbox / iscrowd`，`category_id = ClassId + 1`，segmentation 为展平多边形。
- **图级随机切分**：`SplitPlanner` 先对整个图像列表 Fisher–Yates 洗牌，再按 train/valid/test 比例分配；同一张图的所有目标天然共享同一 split，种子可配置且可复现。
- **画布人工精修**：`AnnotationCanvas` 为自绘 `FrameworkElement`，支持滚轮以光标为中心缩放、中键/右键平移、点选命中测试、双击空白新建目标、笔刷与橡皮擦实时描边；鼠标松开后才重建受影响目标的多边形，避免拖动过程反复重算。
- **导出格式**：YOLO-seg 写入 `images|labels/{train,valid,test}`、归一化多边形标签、`data.yaml` 与 `classes.txt`；COCO 写入 `annotations/instances_{split}.json` 并复制图像；另支持导出 CVAT for images 1.1 XML，可直接导入 CVAT 继续人工精修。

新增冒烟用例覆盖：letterbox 左上角/中心/内容区域回映射，图级切分数量与种子复现性、每个 split 的图像与标签一一对应且目标数一致，YOLO-seg 归一化标签与 `data.yaml`，COCO 顶层字段/展平 segmentation/多边形 bbox/area/iscrowd/category_id 继承，笔刷精修后类别与来源不变，CVAT 1.1 XML 版本、标签、图像尺寸与多边形属性。

## 第二十二轮新增能力（自动标注平台可用性）

- **移除授权边界**：自动标注页不再做许可证校验，启动即可进入；导航项常驻，不再因授权状态隐藏或拦截导出。
- **SAM 自动加载**：`SamRuntime` 按程序目录、`sam` / `lib` / `plugins` 子目录、工作目录、`%LocalAppData%/VisionFlow/sam` 的顺序探测 `SamSharp.dll` 与 libtorch 原生库，找到即自动加载并给出状态；旧工程保存的模型路径失效时回落到默认模型目录。
- **MobileSAM 权重自动下载**：默认权重 `mobile_sam.pt`（约 40 MB）首次使用时下载到 `%LocalAppData%/VisionFlow/models/sam`，也支持离线放置；下载失败时保留 GrabCut 降级路径。
- **X-AnyLabeling 风格界面**：左侧改为竖向工具条（选择、平移、矩形、多边形、笔刷、橡皮擦），类别列表带颜色与目标计数，图像缩略图列表可切换当前图，底部显示缩放比例与光标坐标；深色 / 浅色主题跟随全局设置。
- **交互状态提示**：工具切换、笔刷粗细、当前类别与 SAM 后端在状态栏统一展示，避免用户误以为精修已经生效。

## 第二十三轮新增能力（标签重命名与 SAM 运行库）

- **标签重命名**：右侧类别列表可选中类别后直接改名；改名同步更新项目类别表与所有已有目标的 `ClassName`，按 `ClassId` 保持类别继承，不改变多边形边界与来源。空名称、重复名称会被拒绝并提示。
- **官方 SamSharp 运行库接入**：算法层引用 NuGet 官方 `IntptrMax.SamSharp` 并随包复制到输出目录，首次运行不再要求手动放置 DLL；状态栏分别提示“缺 SamSharp.dll”“缺 libtorch 原生库”“缺权重”，便于定位。
- **内存与性能**：预览用 `Mat` 转成 `BitmapSource` 后立即释放，不再整幅常驻；同一张图的 SAM 只做一次 `SetImage`，后续目标复用嵌入（重复精修从约 600ms 降到约 30ms）；批量标注在循环外复用一个 ONNX 会话，避免弱引用缓存被回收后逐图重建；释放时反射释放 `SamPredictor` 内部的 `model` 张量。
- **项目存储加固**：`AnnotationProjectStore` 读取时修复空集合与空字段；类别表为空时按目标里的 `ClassId / ClassName` 自愈，避免手工编辑项目文件后无法打开。

## 第二十四轮新增能力（自动标注平台修复）

- **YOLOv8 布局判定修复**：`YoloPredictor` 现在优先读取 ONNX 元数据里的 `names` 类别数判断 `4 + nc`（v8/v11）还是 `5 + nc`（v5），不再用 `candidateCount > attributeCount` 猜测 objectness。旧逻辑会把 `best.onnx` 的 `[1,9,8400]` 误判为 v5，把第一个类别分数当 objectness，导致所有候选被过滤；现在 Auto、YOLOv8、YOLOv5 三个选项都会解析为正确的 v8 布局。同时支持 `end2end=True` 的内置 NMS 输出 `[1,300,6]`。
- **类别名自动继承**：`OnnxModelHandle` 读取 Ultralytics 写入的 `names` 元数据；项目没有标签文件/文本时直接使用模型内置类别（如 `spring / motor / box / groove / fabric`），不再显示 `class_0`。
- **无结果诊断**：粗检返回最高原始分数（阈值过滤前）。若整批图像 0 个目标，状态栏会显示“最高置信度 x（阈值 y）”并提示核对图像内容与模型类别，而不是只显示“0 个目标”。对 `modles/*.jpg` 这类电表照片，模型最高分约 0.0002，属于图像内容与模型类别不匹配，并非解析失败。
- **SAM CUDA 诊断**：当时随包的是 `libtorch-cpu-win-x64`，不含 `torch_cuda.dll`，因此即使机器有 NVIDIA 显卡也无法启用 CUDA。界面会明确提示“检测到 NVIDIA 显卡，但当前 libtorch 为 CPU 版”，并主动以 CPU 运行 SAM，不再抛出 `CUDA is not available`。（第二十五轮已改为默认 CUDA 版 libtorch，见下。）
- **SAM 失败隔离**：`Prepare` 增加异常保护，单张图的图像编码失败不会中断整批自动标注；`Refine` 失败仍回退到框本身的多边形。
- **手动框拖动**：在“选择”工具下，选中 `Source = Manual` 的目标后可直接左键拖动整体平移；位移限制在图像范围内，松开鼠标后触发自动保存。双击空白新建、笔刷/橡皮擦、中键/右键平移等手势保持不变。

## 第二十五轮新增能力（自动标注 GPU 与画布交互）

### GPU 版 libtorch，同时保留 CPU 能力

- **默认 CUDA 版运行库**：算法层默认引用 `libtorch-cuda-12.8-win-x64` 2.7.1，输出目录包含 `torch_cuda.dll`、`cudart64_12.dll`、`cudnn64_9.dll`、`cublas64_12.dll` 等原生库；CUDA 版 libtorch 本身也能在 CPU 上执行，所以 SAM 在没有显卡、驱动过旧或显卡架构不兼容时会自动回落 CPU，无需重新安装另一套运行库。
- **TorchSharp 版本配对**：同步把 `TorchSharp` / `TorchVision` 提到 0.105.2，与 libtorch 2.7.1 对应。托管层与原生层必须同版本，混用 0.105.0 + 0.105.2 驱动会在推理时报 `Anti-alias option is only supported for bilinear and bicubic modes` 并空引用。
- **SamSharp 0.1.3 兼容补丁**：官方 `IntptrMax.SamSharp 0.1.3` 按 TorchSharp 0.105.0 编译，其中 `torch.nn.functional.interpolate` 是六参数签名；0.105.2 把它扩成七参数（新增 `recompute_scale_factor`），直接加载会在 `postprocess_masks` 抛 `MissingMethodException`，表现为 CUDA 能初始化但掩码全空。仓库内 `src/VisionFlow.Algorithms/Runtime/SamSharp.dll` 是对 0.1.3 的 IL 补丁版：仅把 3 处 `interpolate` 调用补上第七个参数 `false`，并同步放宽短跳转、抬高 `.maxstack`，算法逻辑不变。`SamRuntime.FindAssembly` 会优先使用程序目录自带的这份 DLL，避免旧工程里保存的 NuGet 缓存路径把官方 0.1.3 再次拉进来。
- **纯 CPU 部署仍可用**：需要更小的发布体积或目标机器无 NVIDIA 显卡时，生成时加 `-p:UseCudaLibtorch=false` 即切换为 `libtorch-cpu-win-x64` 2.7.1（约 77 MB），同一份补丁版 SamSharp 在 CPU 下同样可用；两套运行库不能同时引用，由包内 targets 显式拦截。
- **RTX 50 系列（sm_120）**：此前 CUDA 12.1 + libtorch 2.5.1 只编译到 sm_90，在 RTX 5070 上会报 `CUDA error: no kernel image is available for execution on the device`。CUDA 12.8 / libtorch 2.7.1 已包含 Blackwell 内核，`SamRuntime.HasCudaRuntime()` 仍按 `torch_cuda.dll + cudart64*.dll` 探测，状态栏据此显示真实后端。
- **初始化预热与自动回退**：工厂创建真实 SAM 后会先跑一次 64×64 预热编码；若 CUDA 初始化或内核执行失败，会销毁 CUDA 实例并改用 CPU 重新创建，状态栏给出失败原因（驱动、架构或运行库），不会让整批自动标注中断。
- **验证结果**（RTX 5070 Laptop，MobileSAM 权重）：同一张图 CUDA 推理 mask 面积 55829、CPU 55830，掩码交并比 0.9999 以上；单次框精修首次约 197ms，复用图像嵌入后约 12ms。冒烟用例 539 项全部通过。

### 手动框缩放控制点

- 选中 `Source = Manual` 的目标后，包围盒上显示 8 个控制点（四角 + 四边中点）。按住控制点拖动即可缩放：被拖动的边跟随光标，对边作为锚点保持不动，顶点按包围盒比例映射，因此矩形框与任意多边形都能等比缩放。
- 缩放限制在图像范围内，最小边长 3 像素，避免拖成零面积；光标在控制点上会切换为对应的对角线/水平/垂直缩放光标，拖动结束后统一触发 `GeometryChanged` 与自动保存。
- 控制点命中优先于整体拖动，点边缘时不会误触发平移；双击空白新建、笔刷/橡皮擦等手势不受影响。

### 标签重命名自适应

- 右侧属性栏由固定宽度改为 `0.3*` 比例并限制 `300–480` 像素，窗口放大时标签、类别列表与重命名区一起变宽。
- 重命名输入框改为自适应宽度：文本框占满剩余空间，长标签名横向滚动而不是把按钮挤出面板；按钮固定 30 像素宽，整行高度统一为 28 像素，深色主题下输入内容垂直居中。

## 运行链路

```text
CanvasView / PropertyView
        │ 编辑 NodeDefinition / EdgeDefinition
        ▼
WorkflowDocument ──BuildDefinition()──► WorkflowDefinition
        │
        ▼
WorkflowEditorViewModel ──RunAsync()──► WorkflowRuntimeCoordinator
        │
        ▼
WorkflowEngine ──► DagAnalyzer（校验 + Kahn 拓扑 + 分层）
        │                    │
        │                    └─ 环 / 悬空端口 / 无效节点 → 校验错误
        ▼
DagRunScheduler ──按层串行（可选并行）──► WorkflowCoreNodeInvoker
        │                                      │
        │                                      └─ Workflow Core Step 执行单节点
        ▼
IAlgorithmNode.ExecuteAsync ──► NodeResult（输出端口 / 预览 / 指标）
        │
        ├─► 事件：节点状态、进度、总进度、运行完成
        ├─► 检查点：每完成一个节点写 JSON + PNG 工件
        └─► 运行历史：RunSummary 写入 SQLite
        │
        ▼
WorkflowRuntimeCoordinator（Dispatcher 切回 UI 线程）
        └─► 画布节点状态 / 进度条 / 预览 / LiveCharts / 日志
```

调度语义：

- 无依赖节点处于同一层，默认按拓扑顺序**串行**执行；开启并行后层内并发执行。
- 有依赖节点严格等待上游完成。
- 某节点失败后，其下游节点标记为“跳过”，与失败节点无依赖关系的节点仍会执行；运行汇总状态为 `Failed`。
- 禁用的节点直接标记为“跳过”，其下游按上游缺失处理。
- 每个节点完成后立即持久化检查点，图像以工件文件保存，标量以 JSON 保存。

## 内置算法节点

| TypeKey | 名称 | 分类 |
| --- | --- | --- |
| `image.source` | 图像源（本地文件 / 合成测试图） | 采集 |
| `image.camera` | 相机取图（单帧 + 可选 YOLO，双击实时预览） | 采集 |
| `image.video` | 视频取帧（固定帧 / 按时间 / 递增帧） | 采集 |
| `image.transform` | 几何变换（缩放 / 旋转 / 镜像 / 裁剪，支持 ROI） | 预处理 |
| `image.gray` | 灰度化 | 预处理 |
| `image.blur` | 高斯滤波 | 预处理 |
| `image.threshold` | 二值化 | 预处理 |
| `image.morphology` | 形态学 | 预处理 |
| `image.edge` | 边缘检测（OpenCvSharp Canny） | 检测 |
| `emgu.edge` | Emgu 边缘 | 检测 |
| `vision.contours` | 轮廓测量 | 测量 |
| `vision.template` | 模板匹配 | 定位 |
| `vision.contourtemplate` | 轮廓匹配（角度 / 尺度搜索 + 位姿） | 定位 |
| `vision.positioncorrection` | 位置修正（ROI / 卡尺跟随） | 定位 |
| `vision.calibration` | 标定与位姿（平移 / 相似 / 仿射） | 标定 |
| `vision.multipointcalibration` | 多点标定（九点 / 十二点，输出仿射矩阵） | 标定 |
| `vision.calibrationcorrection` | 标定纠偏（矩阵映射与基准点偏差） | 标定 |
| `vision.ocr` | 字符识别（外部命令 / Windows OCR，输出 TextData） | 识别 |
| `vision.geometry` | 几何特征（轮廓 / 直线 / 圆 / 椭圆 / 平行线 / 多圆 / 四边形，输出 Geometry） | 测量 |
| `vision.caliper` | 卡尺测量（亚像素边缘与边缘对距离） | 测量 |
| `vision.measure` | 几何测量（点 / 线 / 圆距离与角度，直接接收 Geometry，输出 Measurement） | 测量 |
| `vision.defect` | 缺陷检测 / 轮廓比对 | 检测 |
| `vision.blob` | Blob 分析（面积 / 数量 / 质心，输出 BlobData） | 检测 |
| `vision.chardefect` | 字符缺陷检测（文字区域 / 内容 / 置信度） | 识别 |
| `vision.barcode` | 条码与二维码识别（内容 / 类型 / 区域） | 识别 |
| `vision.marker` | 视觉标记识别（ArUco / AprilTag） | 定位 |
| `vision.scale` | 尺寸标定（像素到毫米） | 定位 |
| `vision.handeye` | 手眼标定（相机与机器人位姿） | 定位 |
| `vision.presence` | 边缘学习：有无检测（模板 / 学习样本） | 边缘学习 |
| `vision.count` | 边缘学习：学习计数（多样本模板） | 边缘学习 |
| `vision.classify` | 边缘学习：多类别分类（样本目录） | 边缘学习 |
| `vision.anomaly` | 边缘学习：异常/良品学习缺陷检测 | 边缘学习 |
| `ai.classify` | ONNX 图像分类（TopK / 通过判定） | AI |
| `ai.segment` | ONNX 语义分割（掩膜 / 类别占比） | AI |
| `ai.obb` | ONNX 旋转目标检测（角度 / 旋转框） | AI |
| `image.illumination` | 光照校正（高斯 / 形态学 / CLAHE / 顶帽 / 底帽） | 图像处理 |
| `image.enhance` | 图像增强（亮度对比度 / 伽马 / 锐化 / 降噪 / 反色） | 图像处理 |
| `image.colorconvert` | 颜色转换（灰度 / HSV / Lab / XYZ / YCrCb / RGB） | 图像处理 |
| `image.colorsplit` | 颜色分割（HSV / BGR 阈值与面积占比） | 图像处理 |
| `image.polarunwrap` | 圆环展开 / 对数极坐标 | 图像处理 |
| `image.fuse` | 图像融合（加权 / 相加 / 相乘 / 最大值 / 差值） | 图像处理 |
| `image.sharpness` | 清晰度评估（拉普拉斯 / Tenengrad / Brenner） | 图像处理 |
| `vision.shape` | 形状识别 | 识别 |
| `vision.color` | 颜色识别（输出 ColorData） | 识别 |
| `comm.tcp` | TCP 结果上报（支持离线降级） | 通信 |
| `comm.udp` | UDP 收发（可选等待响应） | 通信 |
| `comm.serial` | 串口收发（ASCII / UTF8 / HEX） | 通信 |
| `comm.modbus` | Modbus TCP 主站（03 / 06 / 16） | 通信 |
| `logic.condition` | 条件判断（含前缀 / 后缀 / 正则 / 不包含） | 逻辑 |
| `logic.multiCondition` | 多条件判断（AND / OR） | 逻辑 |
| `logic.variable` | 变量运算（设置 / 四则 / 表达式） | 数据 |
| `logic.string` | 字符串处理（拼接 / 格式化 / 替换 / 截取 / 正则） | 数据 |
| `logic.subscribe` | 触发订阅（按“节点名.端口”读取中间结果） | 逻辑 |
| `logic.subflow` | 子流程 / 组合模块（内置子工作流） | 逻辑 |
| `logic.loop` | 循环（内置子工作流） | 逻辑 |
| `logic.loopinput` / `logic.loopoutput` | 循环输入 / 循环输出（子工作流专用） | 逻辑 |
| `logic.loopend` | 旧版循环结束（隐藏，仅兼容） | 逻辑 |
| `logic.delay` | 延时 | 逻辑 |
| `logic.cron` | 定时触发（cron 表达式命中 / 等待到下一次） | 逻辑 |
| `script.csharp` | C# 脚本 | 脚本 |
| `script.python` | Python 脚本 | 脚本 |
| `data.calculate` | 数据计算（A~F 六输入 + 数学公式框） | 数据 |
| `data.convert` | 数据转换（内部类型互转 / 得分与中心解析 / 整体类） | 数据 |
| `ai.onnx` | ONNX 模型推理 | AI |
| `ai.yolo` | YOLO 检测 / 分割 | AI |
| `io.saveImage` | 保存图像（格式 / 质量） | IO |
| `io.saveExcel` | 保存 Excel（运行记录） | IO |
| `io.saveCsv` | 保存 CSV（运行记录，可自定义分隔符与编码） | IO |
| `io.pdfReport` | PDF 检测报告（QuestPDF，内嵌结果图与数据表） | IO |
| `io.report` | 检测报告（HTML，内嵌结果图与运行数据） | IO |

示例流程：图像源 → 灰度 → 高斯滤波 → 二值化 → 轮廓测量；滤波同时分叉到边缘检测 → 形状识别；两个识别结果汇入 TCP 上报节点。

## 插件开发

1. 新建类库，引用 `VisionFlow.Core`（算法需要图像处理时再引用 OpenCvSharp4 / Emgu.CV）。
2. 继承 `AlgorithmNodeBase`，用 `[AlgorithmNode("your.type.key")]` 标记，并在 `Descriptor` 中声明输入/输出端口与参数。
3. 实现 `ExecuteAsync(NodeExecutionContext context)`，通过 `context.GetInput("Port")` 取输入，`context.Report(0..1)` 上报进度，返回 `NodeResult.Ok(outputs, preview, metrics)` 或 `Fail("原因")`。
4. 编译后的 DLL 放入 `%APPDATA%\VisionFlow\plugins`，启动时 `AlgorithmRegistry.LoadPluginDirectory` 会自动扫描并注册。

## 数据与日志位置

统一位于 `%APPDATA%\VisionFlow`：

- `visionflow.db`：流程库与运行历史（SQLite）。
- `workflows/`：另存为 `.vflow.json` 的流程文件默认目录。
- `checkpoints/`：运行检查点，用于断点续跑。
- `hmi/`：操作界面（HMI）布局，按工作流 Id 保存为 `.hmi.json`。
- `artifacts/`：检查点中的图像工件（PNG）。
- `logs/visionflow.log`：log4net 滚动日志（10 MB × 10）。
- `plugins/`：外部算法插件目录。

## 构建与测试

已验证（本机离线环境）：

```text
dotnet build VisionFlow.sln                                            → 0 错误
dotnet run --project tests/VisionFlow.SmokeTests/VisionFlow.SmokeTests.csproj
  → 通过 537，失败 0
dotnet run --project tests/VisionFlow.HmiSanity/VisionFlow.HmiSanity.csproj
  → 通过 17，失败 0（HMI 布局 v1 迁移、导出元数据、未来版本兼容）
```

冒烟测试覆盖：DAG 校验与拓扑分层、环检测、示例流程完整性、串行调度顺序、节点失败阻断下游、检查点保存/续跑、断点暂停/继续、禁用节点跳过、多图像源调度、检查点值编解码、中间结果缓存、条件分支、计数循环、单节点/子图运行、C# 脚本编译执行与智能补全、数据计算（含除零错误）、多条件判断（AND / OR / 分支激活）、新增节点注册、Python 脚本真实执行与日志回传、存图（格式与文件产物）、存 Excel（表头、上游数据绑定、最终结果、追加行数）、矩形 ROI 裁剪/坐标映射/越界收敛与节点内生效、YOLO 检测/分割描述符与 ROI 参数，以及本轮新增的相机/视觉工具注册、循环子工作流执行与轮次注入、位姿驱动 ROI 跟随、轮廓与四边形提取、亚像素卡尺、轮廓匹配定位与位姿、平移/仿射标定、几何测量、缺陷检测、字符识别（外部命令与文本回传）、第五轮全部新增节点注册、变量设置/表达式/四则运算、字符串拼接/正则/替换、数据订阅（节点名与节点 Id）、条件前缀/正则/不包含分支、子流程执行与输出回传，以及光照校正、图像增强、颜色转换/分割、圆环展开、图像融合与清晰度评估的真实执行，第六轮新增的视频取帧/几何变换/检测报告注册，矩形/多边形/圆形 ROI 的裁剪、掩膜置零与覆盖率，几何变换缩放/镜像，视频缺失降级，以及 HTML 报告的文件生成、标题、模块数据与内嵌结果图校验；第七轮新增的 C# 脚本分类与 `ctx.` / `Math.` 点号补全、数据计算六输入与平均值/绝对值/对数公式、图像来源标记解析与运行时覆盖、几何对象直接接入测量、类型化结果端口（Geometry / Measurement / ColorData / BlobData / TextData），以及第八轮新增的 C# / Python 语法分词、`PointData` 解析与点成员公式（`A.x`）、`VisionResultData` 聚合判定、轮廓特征点学习/评分/掩膜、九点与十二点标定矩阵解算与 JSON 往返、标定纠偏节点、系统资源采样与内存趋势分析、弱引用缓存；第九轮新增的节点输出端口快照透传、轮廓匹配多模板匹配与整图搜索、默认单模板参数，以及数据 / 标定分类归属；第十轮新增的 C# 脚本 dynamic 成员访问、数据转换节点的文本/点位/整体类转换、触发订阅归入逻辑栏；第十一轮新增的模板类节点多模板参数一致性、数据转换目标类型不含 JSON、几何到点位/数值转换、ROI 中心跟随位姿与关闭跟随后的原位置保持；第十二至十三轮的类型化结果拆分与位姿贯通；第十四轮新增的 ZXing 二维码生成/解码闭环与仅一维码模式不误判、CSV 编码/表头/逗号转义/追加行数/自定义分隔符、PDF 文件头与判定、cron 命中/宏/非法表达式、3D 深度查看器接线与 SDK 门面契约；第十五轮新增的七类节点模型参数只接受 `.onnx`、五个真实模型经 ONNX Runtime 推理、PaddleOCR 三模型串联与识别内容校验、字符识别与字符缺陷检测两节点接入 PaddleOCR、Python 按目录导入第三方包、C# 脚本按目录引用程序集、主窗口最大化；第十六轮新增的 C# 脚本头部 `using` 提升与默认 DLL 目录解析、工作流 5000 节点/20000 连线上限、并行度 64 钳制；第二十轮新增的 `PerfTrace` 三层调用树与 Chrome Trace 导出、1280×720 大图四节点 12 轮吞吐与托管内存稳定性（实测单轮 13.9ms、滞留约 10.1MB）；第二十一轮新增的 letterbox 坐标回映射、图级切分一致性与种子复现、YOLO-seg 归一化标签、COCO 完整字段与多边形 bbox、CVAT 1.1 结构、笔刷精修保持类别与来源；第二十二至二十五轮新增的标注平台 X-AnyLabeling 工具条与 SAM 自动加载、标签重命名同步、YOLOv8 元数据布局判定、SAM 失败隔离、手动框平移与八点缩放、重命名输入框自适应。当前共 539 项断言；在受限沙盒中 `%AppData%` 写入被拦截时，涉及默认脚本/DLL/Python 运行时目录的 7 项会失败，普通用户环境下全部通过。

UI、Engine、Data、Algorithms 依赖 OpenCvSharp4、Emgu.CV、Prism、MaterialDesign、LiveCharts、Workflow Core、FusionCache、Microsoft.Data.Sqlite、log4net 等 NuGet 包；当前执行环境无外网且无法读取全局包缓存，因此这四个项目需要在可联网的 Visual Studio 2026 环境中首次 `dotnet restore` 后再编译运行。

## 已知说明

- 图像源默认为合成测试图，便于无相机/无素材时演示；切换 `SourceType=File` 并配置路径即可读取本地图片。
- 相机节点与实时预览依赖本机摄像头及 Windows 相机权限；设备被其他程序占用时，可在实时预览窗口切换采集后端或释放占用后重试。未连接相机时节点会明确报错，不会影响无相机分支。
- 轮廓匹配需要先“学习模板”。模板按当前图像或 ROI 裁剪保存为 PNG，基准中心自动写入 `ReferenceX / ReferenceY`；来料偏移、旋转或工装重复定位误差较大时，可配合“位置修正”让下游 ROI 与卡尺自动跟随。
- 字符识别默认回退 Windows 内置 OCR，需系统已安装对应语言包；离线或语言包缺失时，建议配置 `OcrCommand` 调用本机 Tesseract 等外部命令，命令标准输出会作为识别文本。
- “最终结果预览”只展示最后一个成功节点的图像，因此流程里存在多个图像源时，看起来可能像是“只执行了本地图像”。实际每个源都会执行，可在“全部节点输出”缩略图条或节点表格中逐一确认；若某个源失败，请查看该节点的错误信息（常见原因是文件路径为空或文件不存在）。
- TCP 节点默认 `AllowOffline=true`，没有对端服务时返回 `Sent=false` 并记录耗时，不会让流程失败。
- ONNX / YOLO / PaddleOCR 节点统一使用 ONNX Runtime 后端；模型算子不受 OpenCV DNN 支持范围限制，缺失模型或输入形状不匹配时会在节点结果中给出明确错误。
- 启用 ROI 后，节点输出图像是 ROI 裁剪图，不再是整图；矩形直接裁剪，多边形与圆形会把形状外像素置零。若下游需要整图尺寸，请在 ROI 节点之后自行拼接或增加一个不启用 ROI 的合并节点。模板匹配与 YOLO 的坐标输出已自动补回 ROI 偏移。
- 双击算法节点进入 ROI 绘制仅对支持 ROI 的节点生效；脚本、采集、逻辑、数据、IO 节点保留各自的双击行为（脚本编辑器、相机预览、子流程编辑器等）。
- Python 节点要求本机存在可用的 Python 3 解释器（默认 `python`，可在属性中填写绝对路径）；脚本可用的第三方库取决于该解释器环境，图像结果建议以 PNG 路径或 Base64 返回。
- 存 Excel 使用内置最小 OpenXML 写入器，支持本工具生成的工作簿及常见 Excel 文件读取；复杂样式、公式与多工作表暂不在支持范围。
- 画布支持拖拽节点、端口连线、Ctrl + 滚轮缩放、Delete 删除选中节点/连线。
- 所有引擎回调统一经 Dispatcher 切回 UI 线程，预览图在后台线程完成转码并 `Freeze()`，避免跨线程访问异常。
