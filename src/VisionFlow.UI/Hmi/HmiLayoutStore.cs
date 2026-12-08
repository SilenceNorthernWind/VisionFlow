using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionFlow.Data.Storage;

namespace VisionFlow.UI.Hmi;

/// <summary>
/// 界面布局的持久化：默认按工作流 Id 存在 %AppData%\VisionFlow\hmi 下，
/// 也支持把整套布局导出为 *.hmi.json 或从文件导入。
/// </summary>
public static class HmiLayoutStore
{
    /// <summary>与 HmiDocument.CurrentVersion 保持一致，写入导出文件。</summary>
    public const int CurrentVersion = HmiDocument.CurrentVersion;

    /// <summary>当前程序版本，保存/导出时写入布局元数据。</summary>
    public static string CurrentAppVersion { get; } =
        typeof(HmiLayoutStore).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>最近一次加载失败的原因，供导入界面提示。</summary>
    public static string? LastError { get; private set; }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string LayoutRoot
    {
        get
        {
            var path = Path.Combine(AppPaths.Root, "hmi");
            Directory.CreateDirectory(path);
            return path;
        }
    }

    public static string DefaultPath(string workflowId)
    {
        var safe = string.IsNullOrWhiteSpace(workflowId) ? "default" : workflowId;
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            safe = safe.Replace(invalid, '_');
        }

        return Path.Combine(LayoutRoot, safe + ".hmi.json");
    }

    public static HmiDocument? LoadForWorkflow(string workflowId)
        => Load(DefaultPath(workflowId));

    public static HmiDocument? Load(string? path)
    {
        LastError = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var document = JsonSerializer.Deserialize<HmiDocument>(File.ReadAllText(path), Options);
            if (document is null)
            {
                return null;
            }

            document.MigrationNotes = Migrate(document).ToList();
            document.FilePath = path;
            return document;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
    }

    public static void Save(HmiDocument document, string? path = null)
    {
        var target = string.IsNullOrWhiteSpace(path) ? DefaultPath(document.WorkflowId) : path;
        var directory = Path.GetDirectoryName(target);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 每次写盘都标记为当前结构版本，并记录程序版本与时间。
        document.Version = HmiDocument.CurrentVersion;
        document.AppVersion = CurrentAppVersion;
        document.SavedAt = DateTimeOffset.Now;

        var json = JsonSerializer.Serialize(document, Options);
        var temp = target + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, target, overwrite: true);
        document.FilePath = target;
    }

    /// <summary>
    /// 把任意版本的布局逐级迁移到当前版本。
    /// 新增字段时按“从 vN 到 vN+1”追加一步，保证旧文件始终能打开。
    /// </summary>
    public static IReadOnlyList<string> Migrate(HmiDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var notes = new List<string>();

        if (document.Version <= 0)
        {
            document.Version = 1;
            notes.Add("旧布局未标记版本，按 v1 处理。");
        }

        if (document.Version > HmiDocument.CurrentVersion)
        {
            notes.Add($"布局版本 v{document.Version} 高于当前程序支持的 v{HmiDocument.CurrentVersion}，已按兼容模式加载，较新的字段可能被忽略。");
        }

        if (document.Version < 2)
        {
            MigrateV1ToV2(document);
            document.Version = 2;
            notes.Add("布局已从 v1 升级到 v2：新增运行模式“绑定值变化闪烁”开关，原有控件与绑定保持不变。");
        }

        document.Version = HmiDocument.CurrentVersion;
        Normalize(document);
        return notes;
    }

    private static void MigrateV1ToV2(HmiDocument document)
    {
        // v2 只新增了界面级开关，旧布局默认开启即可；这里显式赋值避免反序列化默认值被改。
        document.HighlightChanges = true;
        document.AppVersion ??= string.Empty;
    }

    /// <summary>通过 JSON 往返做深拷贝，供“复制页面/控件”等操作使用。</summary>
    public static HmiDocument Clone(HmiDocument document)
    {
        var json = JsonSerializer.Serialize(document, Options);
        var clone = JsonSerializer.Deserialize<HmiDocument>(json, Options) ?? new HmiDocument();
        Migrate(clone);
        return clone;
    }

    private static void Normalize(HmiDocument document)
    {
        document.Name = string.IsNullOrWhiteSpace(document.Name) ? "操作界面" : document.Name;
        document.AppVersion ??= string.Empty;

        if (document.Pages.Count == 0)
        {
            document.Pages.Add(new HmiPage { Name = "主界面" });
        }

        foreach (var page in document.Pages)
        {
            page.Name = string.IsNullOrWhiteSpace(page.Name) ? "主界面" : page.Name;
            page.Background ??= string.Empty;
            page.Controls ??= new();
            foreach (var control in page.Controls)
            {
                control.Binding ??= new HmiBinding();
                control.Name = string.IsNullOrWhiteSpace(control.Name)
                    ? HmiControlCatalog.TitleOf(control.Kind)
                    : control.Name;
                control.Text ??= string.Empty;
                control.Unit ??= string.Empty;
                control.Foreground ??= string.Empty;
                control.Background ??= string.Empty;

                if (control.Kind is HmiControlKind.Slider or HmiControlKind.ProgressBar)
                {
                    if (control.MaxValue <= control.MinValue)
                    {
                        control.MaxValue = control.MinValue + 1;
                    }
                }

                if (string.IsNullOrWhiteSpace(control.Id))
                {
                    control.Id = Guid.NewGuid().ToString("N");
                }
            }
        }

        if (document.SelectedPageIndex < 0 || document.SelectedPageIndex >= document.Pages.Count)
        {
            document.SelectedPageIndex = 0;
        }
    }
}