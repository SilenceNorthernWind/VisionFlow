using System.Text.Json;
using VisionFlow.Core.Models;

namespace VisionFlow.Data.Storage;

/// <summary>工作流 JSON 文件读写（.vflow.json）。</summary>
public sealed class JsonWorkflowStore
{
    private readonly JsonSerializerOptions _options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public async Task SaveAsync(WorkflowDefinition workflow, string filePath, CancellationToken cancellationToken = default)
    {
        workflow.UpdatedAt = DateTimeOffset.Now;
        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(workflow, _options);
        var tempPath = filePath + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, filePath, overwrite: true);
    }

    public async Task<WorkflowDefinition?> LoadAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath)) return null;

        var json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<WorkflowDefinition>(json, _options);
    }

    public string Serialize(WorkflowDefinition workflow) => JsonSerializer.Serialize(workflow, _options);

    public WorkflowDefinition? Deserialize(string json) => JsonSerializer.Deserialize<WorkflowDefinition>(json, _options);
}
