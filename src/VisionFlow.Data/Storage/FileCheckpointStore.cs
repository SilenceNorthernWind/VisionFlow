using System.Text.Json;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Models;

namespace VisionFlow.Data.Storage;

/// <summary>检查点 JSON 文件存储：每次节点完成写一次，采用临时文件 + 原子替换。</summary>
public sealed class FileCheckpointStore : ICheckpointStore
{
    private readonly string _directory;
    private readonly JsonSerializerOptions _options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public FileCheckpointStore(string? directory = null)
    {
        _directory = string.IsNullOrWhiteSpace(directory) ? AppPaths.Checkpoints : directory;
        Directory.CreateDirectory(_directory);
    }

    public async Task SaveAsync(RunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        checkpoint.UpdatedAt = DateTimeOffset.Now;
        var json = JsonSerializer.Serialize(checkpoint, _options);
        var path = GetPath(checkpoint.RunId);
        var temp = path + ".tmp";

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.WriteAllTextAsync(temp, json, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<RunCheckpoint?> LoadAsync(string runId, CancellationToken cancellationToken = default)
    {
        var path = GetPath(runId);
        if (!File.Exists(path)) return null;

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<RunCheckpoint>(json, _options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task DeleteAsync(string runId, CancellationToken cancellationToken = default)
    {
        var path = GetPath(runId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<string>> ListIncompleteRunIdsAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<string>();

        foreach (var file in Directory.EnumerateFiles(_directory, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var json = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                var checkpoint = JsonSerializer.Deserialize<RunCheckpoint>(json, _options);
                if (checkpoint is not null
                    && checkpoint.Status is RunStatus.Running or RunStatus.Paused
                    && checkpoint.CompletedNodeIds.Count > 0)
                {
                    result.Add(checkpoint.RunId);
                }
            }
            catch
            {
                // 损坏的检查点不影响其它文件枚举。
            }
        }

        return result;
    }

    private string GetPath(string runId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(runId.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return Path.Combine(_directory, safe + ".json");
    }
}
