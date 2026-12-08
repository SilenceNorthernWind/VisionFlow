namespace VisionFlow.Data.Storage;

/// <summary>应用统一的数据目录（用户 AppData 下，避免写入安装目录）。</summary>
public static class AppPaths
{
    private static readonly Lazy<string> RootLazy = new(ResolveRoot);

    public static string Root => RootLazy.Value;

    public static string Workflows => Ensure("workflows");

    public static string Runs => Ensure("runs");

    public static string Checkpoints => Ensure("checkpoints");

    public static string Artifacts => Ensure("artifacts");

    public static string Logs => Ensure("logs");

    public static string Plugins => Ensure("plugins");

    /// <summary>学习模板的默认缓存目录；每次添加模板生成新文件，不覆盖已有模板。</summary>
    public static string Templates => Ensure("templates");

    public static string DatabaseFile => Path.Combine(Root, "visionflow.db");

    /// <summary>界面偏好（语言等）的配置文件。</summary>
    public static string SettingsFile => Path.Combine(Root, "settings.json");

    public static string LogFile => Path.Combine(Logs, "visionflow.log");

    private static string ResolveRoot()
    {
        var basePath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(basePath))
        {
            basePath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        if (string.IsNullOrWhiteSpace(basePath))
        {
            basePath = Path.GetTempPath();
        }

        var root = Path.Combine(basePath, "VisionFlow");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string Ensure(string child)
    {
        var path = Path.Combine(Root, child);
        Directory.CreateDirectory(path);
        return path;
    }
}
