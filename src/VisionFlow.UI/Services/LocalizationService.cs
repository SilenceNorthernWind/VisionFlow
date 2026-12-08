using System.ComponentModel;
using System.IO;
using System.Text.Json;
using VisionFlow.Data.Storage;

namespace VisionFlow.UI.Services;

public sealed record LanguageOption(string Code, string DisplayName, string NativeName);

/// <summary>
/// 运行时多语言服务：内置中英文资源，支持切换、持久化与数据绑定刷新。
/// XAML 通过 loc:Loc 标记扩展绑定到索引器，切换语言时统一刷新。
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public const string Chinese = "zh-CN";
    public const string English = "en-US";

    private static readonly Dictionary<string, Dictionary<string, string>> Catalog = BuildCatalog();

    private string _language = Chinese;

    private LocalizationService()
    {
    }

    /// <summary>XAML 标记扩展使用的共享实例，同时由依赖注入容器注册。</summary>
    public static LocalizationService Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? LanguageChanged;

    public IReadOnlyList<LanguageOption> Languages { get; } = new[]
    {
        new LanguageOption(Chinese, "中文", "中文"),
        new LanguageOption(English, "English", "English")
    };

    public string CurrentLanguage
    {
        get => _language;
        private set
        {
            if (string.Equals(_language, value, StringComparison.OrdinalIgnoreCase)) return;
            _language = Catalog.ContainsKey(value) ? value : Chinese;
        }
    }

    public bool IsEnglish => string.Equals(_language, English, StringComparison.OrdinalIgnoreCase);

    /// <summary>多语言文本索引器。缺失的键回退中文，再回退键名，避免界面出现空白。</summary>
    public string this[string key]
    {
        get
        {
            if (string.IsNullOrWhiteSpace(key)) return string.Empty;

            if (Catalog.TryGetValue(_language, out var table) && table.TryGetValue(key, out var value))
            {
                return value;
            }

            if (Catalog.TryGetValue(Chinese, out var fallback) && fallback.TryGetValue(key, out var text))
            {
                return text;
            }

            return key;
        }
    }

    /// <summary>读取上次保存的语言；失败时保持中文。</summary>
    public void Initialize()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile)) return;
            using var stream = File.OpenRead(AppPaths.SettingsFile);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.TryGetProperty("language", out var language)
                && language.ValueKind == JsonValueKind.String)
            {
                CurrentLanguage = language.GetString() ?? Chinese;
            }
        }
        catch
        {
            // 配置损坏时按默认语言启动。
        }
    }

    public void SetLanguage(string language)
    {
        var next = Catalog.ContainsKey(language) ? language : Chinese;
        if (string.Equals(next, _language, StringComparison.OrdinalIgnoreCase)) return;

        CurrentLanguage = next;
        Save();
        NotifyLanguageChanged();
    }

    /// <summary>在中文与英文之间切换。</summary>
    public void ToggleLanguage()
        => SetLanguage(IsEnglish ? Chinese : English);

    private void NotifyLanguageChanged()
    {
        // Item[] 是索引器绑定的属性名，WPF 据此刷新所有 loc:Loc 绑定。
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnglish)));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(new { language = _language },
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(AppPaths.SettingsFile, json);
        }
        catch
        {
            // 配置不可写时仅影响下次启动的默认语言。
        }
    }

    private static Dictionary<string, Dictionary<string, string>> BuildCatalog()
    {
        var zh = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app.title"] = "VisionFlow · 视觉算法平台",
            ["app.subtitle"] = "视觉算法平台",

            ["nav.editor.title"] = "流程编辑",
            ["nav.editor.subtitle"] = "搭建 DAG 算法流程",
            ["nav.monitor.title"] = "运行监控",
            ["nav.monitor.subtitle"] = "实时进度与结果",
            ["nav.history.title"] = "运行记录",
            ["nav.history.subtitle"] = "历史运行与断点续跑",
            ["nav.log.title"] = "运行日志",
            ["nav.log.subtitle"] = "log4net 实时日志",
            ["nav.dashboard.title"] = "平台概览",
            ["nav.dashboard.subtitle"] = "插件与运行统计",
            ["nav.performance.title"] = "性能分析",
            ["nav.performance.subtitle"] = "耗时火焰图与追踪",
            ["nav.annotation.title"] = "自动标注",
            ["nav.annotation.subtitle"] = "YOLO · SAM · CVAT 标注流水线",

            ["theme.system"] = "跟随系统",
            ["theme.dark"] = "深色",
            ["theme.light"] = "浅色",
            ["theme.label"] = "主题：{0}（单击切换）",

            ["status.idle"] = "就绪",
            ["status.running"] = "运行中",
            ["status.paused"] = "已暂停",
            ["status.completed"] = "已完成",
            ["status.failed"] = "失败",
            ["status.cancelled"] = "已取消",
            ["status.running.short"] = "运行中",
            ["status.completed.short"] = "运行完成",
            ["status.failed.short"] = "运行失败",
            ["status.cancelled.short"] = "运行已取消",
            ["status.lastrun.none"] = "尚无运行记录",
            ["status.lastrun.summary"] = "{0} · {1:0} ms · 成功 {2} / 失败 {3} / 跳过 {4}",
            ["status.resume"] = "正在从检查点续跑…",
            ["status.starting"] = "正在运行…",
            ["status.runto"] = "正在运行到“{0}”…",
            ["status.runsingle"] = "正在单独运行“{0}”…",
            ["status.nocheckpoint"] = "没有可续跑的运行检查点。",
            ["palette.count"] = "{0} 个类型",
            ["palette.filter.tip"] = "按名称、分类或类型键搜索节点",
            ["palette.add.tip"] = "添加到画布",
            ["palette.hint"] = "拖拽条目到画布，或点击 + 快速添加",

            ["log.subtitle"] = "log4net 实时转发 · 文件日志位于 %AppData%/VisionFlow/logs",
            ["log.autoscroll"] = "自动滚动",
            ["log.refresh"] = "刷新过滤",
            ["log.clear"] = "清空显示",

            ["status.stopping"] = "正在停止…",
            ["status.run.end"] = "运行结束 · 成功 {0} / 失败 {1} / 跳过 {2}",

            ["toolbar.new"] = "新建流程",
            ["toolbar.open"] = "打开工作流",
            ["toolbar.save"] = "保存工作流",
            ["toolbar.saveas"] = "另存为",
            ["toolbar.sample"] = "载入内置示例流程",
            ["toolbar.run"] = "运行",
            ["toolbar.run.tip"] = "运行 DAG 流程",
            ["toolbar.pause"] = "暂停",
            ["toolbar.pause.tip"] = "暂停执行",
            ["toolbar.resume"] = "继续",
            ["toolbar.resume.tip"] = "继续执行",
            ["toolbar.stop"] = "停止",
            ["toolbar.stop.tip"] = "停止执行",
            ["toolbar.checkpoint"] = "续跑",
            ["toolbar.checkpoint.tip"] = "从最近一次检查点继续运行",
            ["toolbar.runselected.tip"] = "只运行当前选中节点（输入使用上次运行的中间结果）",
            ["toolbar.runtoselected.tip"] = "运行到当前选中节点（连同所有上游节点）",
            ["toolbar.stopstep.tip"] = "停止单步调试并结束本次调试会话",
            ["toolbar.hmi.tip"] = "打开操作界面设计器（HMI）：拖拽控件并绑定节点输出/参数",
            ["toolbar.trigger.title"] = "外部触发",
            ["toolbar.trigger.protocol"] = "协议",
            ["toolbar.trigger.port"] = "监听端口",
            ["toolbar.trigger.toggle"] = "启动 / 停止",
            ["toolbar.breakpoints"] = "断点",
            ["toolbar.breakpoints.tip"] = "命中断点节点时暂停，便于逐步调试",
            ["toolbar.parallel"] = "并行执行",
            ["toolbar.parallel.tip"] = "同一拓扑层内无依赖节点并行执行（默认串行）",
            ["toolbar.language"] = "切换界面语言（中文 / English）",
            ["toolbar.theme.tip"] = "单击切换 跟随系统 / 深色 / 浅色",

            ["canvas.title"] = "流程画布",
            ["canvas.unsaved"] = "未保存",
            ["canvas.hint"] = "拖动节点 · 空白处拖拽框选 · 拖动端口连线并靠近目标自动吸附 · Ctrl+C/V 复制粘贴 · Ctrl+Z 撤销 · Delete 删除",
            ["canvas.hint.tip"] = "双击脚本节点编辑代码 · 双击算法节点绘制 ROI",
            ["canvas.zoomin"] = "放大",
            ["canvas.zoomout"] = "缩小",
            ["canvas.zoomreset"] = "恢复 100%",
            ["canvas.empty.title"] = "画布还是空的",
            ["canvas.empty.hint"] = "从左侧工具箱拖入算法节点，或者载入内置示例流程",
            ["canvas.menu.deleteconnection"] = "删除连线",
            ["canvas.menu.copyselected"] = "复制所选节点",
            ["canvas.menu.paste"] = "粘贴到画布",
            ["canvas.menu.deleteselected"] = "删除所选节点",
            ["canvas.menu.toolbox.unavailable"] = "节点工具箱不可用",
            ["canvas.menu.toolbox"] = "节点工具箱",
            ["canvas.hint.autoadjust"] = "已连接并自动调整 {0} 个参数（{1}）",

            ["perf.title"] = "性能分析",
            ["perf.subtitle"] = "节点耗时、火焰图与轨迹导出",
            ["perf.refresh"] = "刷新",
            ["perf.export"] = "导出 Trace",
            ["perf.clear"] = "清空",
            ["perf.empty"] = "还没有性能采样。运行一次流程后再回来查看。",
            ["perf.spans"] = "采样点",
            ["perf.threads"] = "线程",
            ["perf.total"] = "总耗时",
            ["perf.flame"] = "火焰图（按时间顺序，越宽耗时越长）",
            ["perf.top"] = "耗时排行",
            ["perf.table.name"] = "名称",
            ["perf.table.category"] = "分类",
            ["perf.table.duration"] = "总耗时 (ms)",
            ["perf.table.count"] = "次数",
            ["perf.export.title"] = "导出性能轨迹",
            ["perf.export.filter"] = "Chrome Trace JSON|*.json|所有文件|*.*",
            ["perf.export.success"] = "已导出：{0}",
            ["perf.export.fail"] = "导出失败：{0}",
            ["perf.export.empty"] = "没有可导出的采样数据。",
            ["perf.legend.run"] = "运行",
            ["perf.legend.node"] = "节点",
            ["perf.legend.algorithm"] = "算法",
            ["perf.legend.render"] = "渲染",
            ["perf.legend.ui"] = "界面",
            ["perf.legend.other"] = "其他",
            ["perf.status"] = "采样 {0} 个 span · 跨 {1} 个线程",

            ["shell.plugin.count"] = "{0} 个节点类型 · {1} 个分类",
            ["shell.trigger.idle"] = "未启动",
            ["shell.trigger.startfail"] = "启动失败：{0}",
            ["shell.trigger.ignored"] = "收到 {0} 触发（{1}），当前正在运行，已忽略。",
            ["shell.trigger.received"] = "收到 {0} 触发：{1}",

            ["performance.menu"] = "性能分析",
            ["common.refresh"] = "刷新",
            ["common.close"] = "关闭",
            ["annotation.title"] = "自动标注平台",
            ["annotation.subtitle"] = "YOLO/RF-DETR 粗检 · SAM 精修 · 画布笔刷 · COCO/YOLO-seg/CVAT 导出",
            ["annotation.defaultname"] = "标注项目",
            ["annotation.project.new"] = "新建项目",
            ["annotation.project.open"] = "打开项目",
            ["annotation.project.save"] = "保存项目",
            ["annotation.project.unsaved"] = "尚未保存",
            ["annotation.project.discard"] = "当前项目的标注尚未保存，确定要新建/打开其他项目吗？",
            ["annotation.import.images"] = "导入图像",
            ["annotation.import.folder"] = "导入文件夹",
            ["annotation.images.title"] = "图像列表",
            ["annotation.image.empty"] = "尚未选择图像",
            ["annotation.image.info"] = "{0} · {1}×{2} · {3} 个目标 · {4}",
            ["annotation.image.delete.confirm"] = "确定从项目中移除“{0}”？（不会删除磁盘文件）",
            ["annotation.image.delete"] = "移除图像",
            ["annotation.stats.images"] = "{0} 张图像",
            ["annotation.stats.objects"] = "{0} 个目标 · {1} 张已标注",
            ["annotation.classes.title"] = "类别名称",
            ["annotation.classes.hint"] = "每行一个类别，顺序即类别 ID；SAM 与笔刷精修不会改变类别。",
            ["annotation.license.title"] = "授权边界",
            ["annotation.license.text"] = "仅可标注你拥有版权或已获授权使用的图像与模型；导出数据集的使用、分发与商用需自行确认符合 YOLO、RF-DETR、SAM/SamSharp 及数据来源的许可协议。",
            ["annotation.license.confirm"] = "我确认拥有数据、模型与导出数据集的使用授权",
            ["annotation.license.required"] = "请先勾选授权确认，再执行自动标注或导出。",
            ["annotation.model.title"] = "粗检模型",
            ["annotation.model.path"] = "YOLO / RF-DETR .onnx",
            ["annotation.model.browse"] = "选择模型",
            ["annotation.model.layout"] = "输出布局",
            ["annotation.model.task"] = "任务类型",
            ["annotation.model.confidence"] = "置信度",
            ["annotation.model.nms"] = "NMS IoU",
            ["annotation.model.pixel"] = "掩码像素阈值",
            ["annotation.model.inputsize"] = "输入尺寸",
            ["annotation.model.maxdet"] = "最多目标",
            ["annotation.layout.auto"] = "自动",
            ["annotation.layout.v5"] = "YOLOv5",
            ["annotation.layout.v8"] = "YOLOv8 / 11",
            ["annotation.layout.detr"] = "RF-DETR",
            ["annotation.task.auto"] = "自动",
            ["annotation.task.detect"] = "目标检测",
            ["annotation.task.segment"] = "实例分割",
            ["annotation.sam.title"] = "SAM 框提示精修",
            ["annotation.sam.toggle"] = "启用 SAM 精修",
            ["annotation.sam.device"] = "设备",
            ["annotation.sam.assembly"] = "SamSharp 程序集",
            ["annotation.sam.model"] = "SAM 模型",
            ["annotation.sam.iterations"] = "GrabCut 迭代",
            ["annotation.auto.title"] = "自动标注",
            ["annotation.auto.selectedonly"] = "仅处理当前图像",
            ["annotation.auto.preserve"] = "保留人工精修目标",
            ["annotation.auto.run"] = "粗检 + 精修",
            ["annotation.auto.cancel"] = "取消",
            ["annotation.tool.title"] = "编辑工具",
            ["annotation.tool.select"] = "选择",
            ["annotation.tool.brush"] = "笔刷",
            ["annotation.tool.eraser"] = "橡皮擦",
            ["annotation.brush.size"] = "笔刷大小",
            ["annotation.zoom.fit"] = "适配窗口",
            ["annotation.prev"] = "上一张",
            ["annotation.next"] = "下一张",
            ["annotation.objects.title"] = "目标列表",
            ["annotation.objects.add"] = "新建目标",
            ["annotation.objects.delete"] = "删除目标",
            ["annotation.objects.clear"] = "清空目标",
            ["annotation.objects.clear.confirm"] = "确定清空“{0}”的全部目标吗？",
            ["annotation.objects.class"] = "类别（SAM/笔刷不改类别）",
            ["annotation.split.title"] = "数据集切分",
            ["annotation.split.train"] = "train",
            ["annotation.split.valid"] = "valid",
            ["annotation.split.test"] = "test",
            ["annotation.split.trainratio"] = "train 比例",
            ["annotation.split.validratio"] = "valid 比例",
            ["annotation.split.testratio"] = "test 比例",
            ["annotation.split.seed"] = "随机种子",
            ["annotation.split.replan"] = "重新切分",
            ["annotation.split.summary"] = "train {0} · valid {1} · test {2}（按图像切分）",
            ["annotation.export.title"] = "导出数据集",
            ["annotation.export.format"] = "目标格式",
            ["annotation.export.folder"] = "导出目录",
            ["annotation.export.cvat"] = "导出 CVAT XML",
            ["annotation.export.run"] = "导出训练数据集",
            ["annotation.hint"] = "左键点选目标 · 选中手动框可拖动 · 笔刷/橡皮擦精修边界 · 双击空白新建目标 · 滚轮缩放 · 中键/右键拖拽平移",
            ["annotation.project.title"] = "项目",
            ["annotation.search.placeholder"] = "搜索文件名…",
            ["annotation.labels.title"] = "标签",
            ["annotation.label.rename"] = "重命名选中标签",
            ["annotation.zoom.in"] = "放大",
            ["annotation.zoom.out"] = "缩小",
            ["annotation.sam.refresh"] = "重新检测 SAM 运行库与模型",
            ["annotation.statusbar.hint"] = "V 选择 · B 笔刷 · E 橡皮 · F 适配窗口 · A/D 切换图像 · Del 删除目标",
            ["annotation.statusbar.cursor"] = "坐标",
            ["annotation.statusbar.zoom"] = "缩放",
            ["annotation.status.ready"] = "就绪：导入图像并选择模型后即可自动标注。",
            ["annotation.status.imagefail"] = "图像读取失败：{0}",
            ["annotation.status.error"] = "操作失败：{0}",
            ["annotation.status.loaded"] = "已打开项目：{0}",
            ["annotation.status.saved"] = "已保存项目：{0}",
            ["annotation.status.imported"] = "已导入 {0} 张图像。",
            ["annotation.status.imported.partial"] = "已导入 {0} 张图像，{1} 张读取失败。",
            ["annotation.status.renamed"] = "标签已重命名为「{0}」，已有目标已同步。",
            ["annotation.status.rename.empty"] = "标签名称不能为空。",
            ["annotation.status.needmodel"] = "请先选择 YOLO / RF-DETR 的 .onnx 粗检模型。",
            ["annotation.status.noimage"] = "请先导入图像。",
            ["annotation.status.auto.start"] = "开始自动标注 {0} 张图像 · {1}",
            ["annotation.status.auto.progress"] = "正在标注 {0}/{1}：{2}",
            ["annotation.status.auto.done"] = "自动标注完成：{0} 张图像 · {1} 个目标 · {2}",
            ["annotation.status.auto.none"] = "粗检完成，但未检测到目标：最高置信度 {0:0.000}（阈值 {1:0.00}）。"
                                              + "请确认图像内容与模型类别（{2}）匹配，或在设置中降低置信度后重试。",
            ["annotation.status.cancelled"] = "自动标注已取消，已完成的目标会保留。",
            ["annotation.status.exporting"] = "正在导出数据集…",
            ["annotation.status.export.done"] = "导出完成：{0} → {1}",
            ["annotation.status.export.warn"] = "导出完成（有警告）：{0} · {1}",
            ["annotation.status.split"] = "已重新切分：{0}",
            ["annotation.status.added"] = "已新建目标，可用笔刷精修边界。",
            ["annotation.status.deleted"] = "已删除目标。",
            ["annotation.status.cleared"] = "已清空当前图像的目标。",
            ["annotation.status.imagedeleted"] = "已从项目移除图像（磁盘文件保留）。",
        };

        var en = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app.title"] = "VisionFlow · Vision Algorithm Platform",
            ["app.subtitle"] = "Vision Algorithm Platform",

            ["nav.editor.title"] = "Editor",
            ["nav.editor.subtitle"] = "Build DAG workflows",
            ["nav.monitor.title"] = "Monitor",
            ["nav.monitor.subtitle"] = "Live progress and results",
            ["nav.history.title"] = "History",
            ["nav.history.subtitle"] = "Past runs and checkpoints",
            ["nav.log.title"] = "Logs",
            ["nav.log.subtitle"] = "log4net live log",
            ["nav.dashboard.title"] = "Overview",
            ["nav.dashboard.subtitle"] = "Plugins and run statistics",
            ["nav.performance.title"] = "Profiler",
            ["nav.annotation.title"] = "Auto Label",
            ["nav.annotation.subtitle"] = "YOLO · SAM · CVAT pipeline",
            ["nav.performance.subtitle"] = "Flame graph and traces",

            ["theme.system"] = "Follow system",
            ["theme.dark"] = "Dark",
            ["theme.light"] = "Light",
            ["theme.label"] = "Theme: {0} (click to switch)",

            ["status.idle"] = "Ready",
            ["status.running"] = "Running",
            ["status.paused"] = "Paused",
            ["status.completed"] = "Completed",
            ["status.failed"] = "Failed",
            ["status.cancelled"] = "Cancelled",
            ["status.running.short"] = "Running",
            ["status.completed.short"] = "Completed",
            ["status.failed.short"] = "Failed",
            ["status.cancelled.short"] = "Cancelled",
            ["status.lastrun.none"] = "No runs yet",
            ["status.lastrun.summary"] = "{0} · {1:0} ms · {2} succeeded / {3} failed / {4} skipped",
            ["status.resume"] = "Resuming from checkpoint…",
            ["status.starting"] = "Running…",
            ["status.runto"] = "Running up to \"{0}\"…",
            ["status.runsingle"] = "Running \"{0}\" only…",
            ["status.nocheckpoint"] = "No resumable checkpoint found.",
            ["palette.count"] = "{0} types",
            ["palette.filter.tip"] = "Search by name, category or type key",
            ["palette.add.tip"] = "Add to canvas",
            ["palette.hint"] = "Drag an item to the canvas, or click + to add quickly",

            ["log.subtitle"] = "log4net live forwarding · file logs under %AppData%/VisionFlow/logs",
            ["log.autoscroll"] = "Auto-scroll",
            ["log.refresh"] = "Refresh filter",
            ["log.clear"] = "Clear view",

            ["status.stopping"] = "Stopping…",
            ["status.run.end"] = "Run finished · {0} succeeded / {1} failed / {2} skipped",

            ["toolbar.new"] = "New workflow",
            ["toolbar.open"] = "Open workflow",
            ["toolbar.save"] = "Save workflow",
            ["toolbar.saveas"] = "Save as",
            ["toolbar.sample"] = "Load built-in sample",
            ["toolbar.run"] = "Run",
            ["toolbar.run.tip"] = "Run the DAG workflow",
            ["toolbar.pause"] = "Pause",
            ["toolbar.pause.tip"] = "Pause execution",
            ["toolbar.resume"] = "Resume",
            ["toolbar.resume.tip"] = "Resume execution",
            ["toolbar.stop"] = "Stop",
            ["toolbar.stop.tip"] = "Stop execution",
            ["toolbar.checkpoint"] = "Resume run",
            ["toolbar.checkpoint.tip"] = "Resume from the latest checkpoint",
            ["toolbar.runselected.tip"] = "Run only the selected node using cached inputs",
            ["toolbar.runtoselected.tip"] = "Run up to the selected node (including upstream)",
            ["toolbar.stopstep.tip"] = "Stop step debugging",
            ["toolbar.hmi.tip"] = "Open HMI designer: drag controls and bind node outputs/parameters",
            ["toolbar.trigger.title"] = "External trigger",
            ["toolbar.trigger.protocol"] = "Protocol",
            ["toolbar.trigger.port"] = "Listen port",
            ["toolbar.trigger.toggle"] = "Start / Stop",
            ["toolbar.breakpoints"] = "Breakpoints",
            ["toolbar.breakpoints.tip"] = "Pause when a breakpoint node is hit",
            ["toolbar.parallel"] = "Parallel",
            ["toolbar.parallel.tip"] = "Run independent nodes in the same layer in parallel",
            ["toolbar.language"] = "Switch language (Chinese / English)",
            ["toolbar.theme.tip"] = "Click to cycle system / dark / light theme",

            ["canvas.title"] = "Workflow canvas",
            ["canvas.unsaved"] = "Unsaved",
            ["canvas.hint"] = "Drag nodes · box-select on empty space · drag ports to auto-snap · Ctrl+C/V copy-paste · Ctrl+Z undo · Delete",
            ["canvas.hint.tip"] = "Double-click script nodes to edit code · double-click algorithm nodes to draw ROI",
            ["canvas.zoomin"] = "Zoom in",
            ["canvas.zoomout"] = "Zoom out",
            ["canvas.zoomreset"] = "Reset to 100%",
            ["canvas.empty.title"] = "Canvas is empty",
            ["canvas.empty.hint"] = "Drag algorithm nodes from the left toolbox, or load the built-in sample",
            ["canvas.menu.deleteconnection"] = "Delete connection",
            ["canvas.menu.copyselected"] = "Copy selected nodes",
            ["canvas.menu.paste"] = "Paste to canvas",
            ["canvas.menu.deleteselected"] = "Delete selected nodes",
            ["canvas.menu.toolbox.unavailable"] = "Node toolbox unavailable",
            ["canvas.menu.toolbox"] = "Node toolbox",
            ["canvas.hint.autoadjust"] = "Connected and auto-tuned {0} parameter(s) on {1}",

            ["perf.title"] = "Profiler",
            ["perf.subtitle"] = "Node timings, flame graph and trace export",
            ["perf.refresh"] = "Refresh",
            ["perf.export"] = "Export trace",
            ["perf.clear"] = "Clear",
            ["perf.empty"] = "No samples yet. Run a workflow and come back.",
            ["perf.spans"] = "Spans",
            ["perf.threads"] = "Threads",
            ["perf.total"] = "Total",
            ["perf.flame"] = "Flame graph (time-ordered, width = duration)",
            ["perf.top"] = "Top consumers",
            ["perf.table.name"] = "Name",
            ["perf.table.category"] = "Category",
            ["perf.table.duration"] = "Total (ms)",
            ["perf.table.count"] = "Count",
            ["perf.export.title"] = "Export performance trace",
            ["perf.export.filter"] = "Chrome Trace JSON|*.json|All files|*.*",
            ["perf.export.success"] = "Exported: {0}",
            ["perf.export.fail"] = "Export failed: {0}",
            ["perf.export.empty"] = "No samples to export.",
            ["perf.legend.run"] = "Run",
            ["perf.legend.node"] = "Node",
            ["perf.legend.algorithm"] = "Algorithm",
            ["perf.legend.render"] = "Render",
            ["perf.legend.ui"] = "UI",
            ["perf.legend.other"] = "Other",
            ["perf.status"] = "{0} spans across {1} threads",

            ["shell.plugin.count"] = "{0} node types · {1} categories",
            ["shell.trigger.idle"] = "Not started",
            ["shell.trigger.startfail"] = "Start failed: {0}",
            ["shell.trigger.ignored"] = "Received {0} trigger ({1}) while a run is in progress; ignored.",
            ["shell.trigger.received"] = "Received {0} trigger: {1}",

            ["performance.menu"] = "Profiler",
            ["common.refresh"] = "Refresh",
            ["common.close"] = "Close",
            ["annotation.title"] = "Auto Annotation",
            ["annotation.subtitle"] = "YOLO/RF-DETR coarse detection · SAM refine · canvas brush · COCO/YOLO-seg/CVAT export",
            ["annotation.defaultname"] = "Annotation project",
            ["annotation.project.new"] = "New project",
            ["annotation.project.open"] = "Open project",
            ["annotation.project.save"] = "Save project",
            ["annotation.project.unsaved"] = "Not saved",
            ["annotation.project.discard"] = "The current project has unsaved annotations. Create/open another project?",
            ["annotation.import.images"] = "Import images",
            ["annotation.import.folder"] = "Import folder",
            ["annotation.images.title"] = "Images",
            ["annotation.image.empty"] = "No image selected",
            ["annotation.image.info"] = "{0} · {1}×{2} · {3} objects · {4}",
            ["annotation.image.delete.confirm"] = "Remove \"{0}\" from the project? The file on disk is kept.",
            ["annotation.image.delete"] = "Remove image",
            ["annotation.stats.images"] = "{0} images",
            ["annotation.stats.objects"] = "{0} objects · {1} labeled images",
            ["annotation.classes.title"] = "Class names",
            ["annotation.classes.hint"] = "One class per line; order is the class id. SAM and brush edits never change the class.",
            ["annotation.license.title"] = "License boundary",
            ["annotation.license.text"] = "Only annotate images and models you own or are licensed to use. You are responsible for ensuring exported datasets comply with the YOLO, RF-DETR, SAM/SamSharp and data-source licenses.",
            ["annotation.license.confirm"] = "I confirm I am authorized to use the data, models and exported datasets",
            ["annotation.license.required"] = "Confirm the authorization checkbox before auto-annotating or exporting.",
            ["annotation.model.title"] = "Coarse detector",
            ["annotation.model.path"] = "YOLO / RF-DETR .onnx",
            ["annotation.model.browse"] = "Choose model",
            ["annotation.model.layout"] = "Output layout",
            ["annotation.model.task"] = "Task",
            ["annotation.model.confidence"] = "Confidence",
            ["annotation.model.nms"] = "NMS IoU",
            ["annotation.model.pixel"] = "Mask pixel threshold",
            ["annotation.model.inputsize"] = "Input size",
            ["annotation.model.maxdet"] = "Max objects",
            ["annotation.layout.auto"] = "Auto",
            ["annotation.layout.v5"] = "YOLOv5",
            ["annotation.layout.v8"] = "YOLOv8 / 11",
            ["annotation.layout.detr"] = "RF-DETR",
            ["annotation.task.auto"] = "Auto",
            ["annotation.task.detect"] = "Detection",
            ["annotation.task.segment"] = "Instance segmentation",
            ["annotation.sam.title"] = "SAM box refinement",
            ["annotation.sam.toggle"] = "Enable SAM refinement",
            ["annotation.sam.device"] = "Device",
            ["annotation.sam.assembly"] = "SamSharp assembly",
            ["annotation.sam.model"] = "SAM model",
            ["annotation.sam.iterations"] = "GrabCut iterations",
            ["annotation.auto.title"] = "Auto annotation",
            ["annotation.auto.selectedonly"] = "Current image only",
            ["annotation.auto.preserve"] = "Keep manual objects",
            ["annotation.auto.run"] = "Detect + refine",
            ["annotation.auto.cancel"] = "Cancel",
            ["annotation.tool.title"] = "Tool",
            ["annotation.tool.select"] = "Select",
            ["annotation.tool.brush"] = "Brush",
            ["annotation.tool.eraser"] = "Eraser",
            ["annotation.brush.size"] = "Brush size",
            ["annotation.zoom.fit"] = "Fit",
            ["annotation.prev"] = "Previous",
            ["annotation.next"] = "Next",
            ["annotation.objects.title"] = "Objects",
            ["annotation.objects.add"] = "New object",
            ["annotation.objects.delete"] = "Delete object",
            ["annotation.objects.clear"] = "Clear objects",
            ["annotation.objects.clear.confirm"] = "Clear all objects on \"{0}\"?",
            ["annotation.objects.class"] = "Class (SAM/brush keeps class)",
            ["annotation.split.title"] = "Dataset split",
            ["annotation.split.train"] = "train",
            ["annotation.split.valid"] = "valid",
            ["annotation.split.test"] = "test",
            ["annotation.split.trainratio"] = "train ratio",
            ["annotation.split.validratio"] = "valid ratio",
            ["annotation.split.testratio"] = "test ratio",
            ["annotation.split.seed"] = "Random seed",
            ["annotation.split.replan"] = "Re-split",
            ["annotation.split.summary"] = "train {0} · valid {1} · test {2} (image-level)",
            ["annotation.export.title"] = "Export dataset",
            ["annotation.export.format"] = "Format",
            ["annotation.export.folder"] = "Output folder",
            ["annotation.export.cvat"] = "Export CVAT XML",
            ["annotation.export.run"] = "Export training set",
            ["annotation.hint"] = "Click to select · drag a selected manual box to move it · brush/eraser edits boundaries · double-click empty space to add · wheel zoom · middle/right drag to pan",
            ["annotation.project.title"] = "Project",
            ["annotation.search.placeholder"] = "Search file name…",
            ["annotation.labels.title"] = "Labels",
            ["annotation.label.rename"] = "Rename selected label",
            ["annotation.zoom.in"] = "Zoom in",
            ["annotation.zoom.out"] = "Zoom out",
            ["annotation.sam.refresh"] = "Re-detect the SAM runtime and model",
            ["annotation.statusbar.hint"] = "V select · B brush · E eraser · F fit · A/D switch image · Del delete object",
            ["annotation.statusbar.cursor"] = "Cursor",
            ["annotation.statusbar.zoom"] = "Zoom",
            ["annotation.status.ready"] = "Ready: import images and choose a model.",
            ["annotation.status.imagefail"] = "Failed to read image: {0}",
            ["annotation.status.error"] = "Operation failed: {0}",
            ["annotation.status.loaded"] = "Project opened: {0}",
            ["annotation.status.saved"] = "Project saved: {0}",
            ["annotation.status.imported"] = "Imported {0} image(s).",
            ["annotation.status.imported.partial"] = "Imported {0} image(s), {1} failed.",
            ["annotation.status.renamed"] = "Label renamed to \"{0}\"; existing objects were updated.",
            ["annotation.status.rename.empty"] = "Label name cannot be empty.",
            ["annotation.status.needmodel"] = "Choose a YOLO / RF-DETR .onnx detector first.",
            ["annotation.status.noimage"] = "Import images first.",
            ["annotation.status.auto.start"] = "Auto-annotating {0} image(s) · {1}",
            ["annotation.status.auto.progress"] = "Annotating {0}/{1}: {2}",
            ["annotation.status.auto.done"] = "Auto annotation finished: {0} image(s) · {1} object(s) · {2}",
            ["annotation.status.auto.none"] = "Auto annotation finished, but no object was detected: best confidence {0:0.000} "
                                              + "(threshold {1:0.00}). Check that the image content matches the model classes ({2}), "
                                              + "or lower the confidence and retry.",
            ["annotation.status.cancelled"] = "Auto annotation cancelled; finished objects are kept.",
            ["annotation.status.exporting"] = "Exporting dataset…",
            ["annotation.status.export.done"] = "Exported: {0} → {1}",
            ["annotation.status.export.warn"] = "Exported with warnings: {0} · {1}",
            ["annotation.status.split"] = "Re-split: {0}",
            ["annotation.status.added"] = "Object created. Use the brush to refine its boundary.",
            ["annotation.status.deleted"] = "Object deleted.",
            ["annotation.status.cleared"] = "All objects on the current image cleared.",
            ["annotation.status.imagedeleted"] = "Image removed from the project (file kept).",
        };

        return new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            [Chinese] = zh,
            [English] = en
        };
    }
}
