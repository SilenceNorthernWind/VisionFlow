using System.IO;
using System.Text.Json;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Data.Storage;

namespace VisionFlow.UI.Imaging;

/// <summary>
/// 模板缓存目录：每次添加模板都生成一个新的 PNG 文件，避免覆盖之前学习或添加的模板。
/// </summary>
public static class TemplateStorage
{
    /// <summary>为节点生成一个尚未存在的模板文件路径（不创建文件）。</summary>
    public static string CreateTemplatePath(string nodeName, string? fileName = null)
    {
        var safeName = Sanitize(string.IsNullOrWhiteSpace(nodeName) ? "node" : nodeName);
        var folder = Path.Combine(AppPaths.Templates, safeName);
        Directory.CreateDirectory(folder);

        var baseName = Sanitize(fileName is { Length: > 0 }
            ? Path.GetFileNameWithoutExtension(fileName)
            : $"{safeName}_template");
        if (baseName.Length == 0)
        {
            baseName = "template";
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var candidate = Path.Combine(folder, $"{baseName}_{stamp}.png");
        var index = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(folder, $"{baseName}_{stamp}_{index}.png");
            index++;
        }

        return candidate;
    }

    public static void SaveDrawingState(string templatePath, TemplateDrawingState state)
        => File.WriteAllText(DrawingStatePath(templatePath), JsonSerializer.Serialize(state));

    public static bool TryLoadDrawingState(string templatePath, out TemplateDrawingState? state, out string? error)
    {
        state = null;
        error = null;
        var path = DrawingStatePath(templatePath);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            state = JsonSerializer.Deserialize<TemplateDrawingState>(File.ReadAllText(path));
            return state is not null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string DrawingStatePath(string templatePath) => templatePath + ".drawing.json";

    /// <summary>读取多模板列表：按行/分号拆分，去掉空白与重复项。</summary>
    public static List<string> ParseGroup(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var line in text.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = line.Trim();
            if (path.Length > 0 && !result.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(path);
            }
        }

        return result;
    }

    public sealed class TemplateDrawingState
    {
        public string RoiShape { get; set; } = "矩形";
        public double RoiX { get; set; }
        public double RoiY { get; set; }
        public double RoiWidth { get; set; }
        public double RoiHeight { get; set; }
        public double RoiCenterX { get; set; }
        public double RoiCenterY { get; set; }
        public double RoiRadius { get; set; }
        public List<double[]> RoiPoints { get; set; } = new();
        public List<MaskRegion> Masks { get; set; } = new();
    }

    private static string Sanitize(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = text.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars).Trim().TrimEnd('.');
    }
}
