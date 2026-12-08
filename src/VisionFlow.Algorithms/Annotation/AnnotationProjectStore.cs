using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisionFlow.Algorithms.Annotation;

/// <summary>标注项目 JSON 存储。默认根目录为 %AppData%/VisionFlow/annotation。</summary>
public static class AnnotationProjectStore
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DefaultRoot
    {
        get
        {
            var basePath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(basePath))
            {
                basePath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }

            if (string.IsNullOrWhiteSpace(basePath)) basePath = Path.GetTempPath();
            return Path.Combine(basePath, "VisionFlow", "annotation");
        }
    }

    public static string DefaultProjectPath(string? name)
    {
        var safe = SanitizeName(name);
        return Path.Combine(DefaultRoot, $"{safe}.vfann.json");
    }

    public static void Save(AnnotationProject project, string path)
    {
        if (project is null) throw new ArgumentNullException(nameof(project));
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("保存路径不能为空。", nameof(path));

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);

        var json = JsonSerializer.Serialize(project, SerializerOptions);
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    public static AnnotationProject Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("标注项目文件不存在。", path);
        }

        var json = File.ReadAllText(path, Encoding.UTF8);
        var project = JsonSerializer.Deserialize<AnnotationProject>(json, SerializerOptions)
                      ?? throw new InvalidDataException("标注项目文件内容为空。");

        Normalize(project);
        return project;
    }

    /// <summary>修复旧文件或手工编辑造成的空字段，保证界面与导出不会空引用。</summary>
    public static void Normalize(AnnotationProject project)
    {
        project.Name = string.IsNullOrWhiteSpace(project.Name) ? "未命名标注项目" : project.Name;
        project.ClassNames ??= new List<string>();
        project.Images ??= new ObservableCollection<AnnotationImage>();
        project.Settings ??= new AnnotationInferenceOptions();

        foreach (var image in project.Images)
        {
            image.Objects ??= new ObservableCollection<AnnotationObject>();
            if (string.IsNullOrWhiteSpace(image.FileName))
            {
                image.FileName = string.IsNullOrWhiteSpace(image.Path) ? image.Id : Path.GetFileName(image.Path);
            }

            foreach (var obj in image.Objects)
            {
                obj.Polygon ??= new List<AnnotationPoint>();
            }
        }
    }

    private static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "annotation-project";

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var character in name.Trim())
        {
            builder.Append(invalid.Contains(character) ? '_' : character);
        }

        var result = builder.ToString().Trim();
        return string.IsNullOrWhiteSpace(result) ? "annotation-project" : result;
    }
}
