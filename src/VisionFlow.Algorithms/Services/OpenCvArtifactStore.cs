using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Abstractions;

namespace VisionFlow.Algorithms.Services;

/// <summary>将图像输出以 PNG 落盘，供运行检查点重启恢复。</summary>
public sealed class OpenCvArtifactStore : IRunArtifactStore
{
    private readonly string _rootDirectory;

    public OpenCvArtifactStore(string? rootDirectory = null)
    {
        _rootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Path.GetTempPath(), "VisionFlow", "artifacts")
            : rootDirectory;
    }

    public string RootDirectory => _rootDirectory;

    public bool CanStore(object? value) => value is OpenCvImagePayload or Mat;

    public Task<string> SaveAsync(
        string runId,
        string nodeId,
        string port,
        object value,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var mat = value switch
        {
            OpenCvImagePayload payload => payload.Mat,
            Mat direct => direct,
            _ => throw new InvalidOperationException($"不支持的图像类型：{value?.GetType().FullName}")
        };

        var directory = Path.Combine(_rootDirectory, Sanitize(runId));
        Directory.CreateDirectory(directory);

        var fileName = $"{Sanitize(nodeId)}_{Sanitize(port)}.png";
        var filePath = Path.Combine(directory, fileName);

        if (!Cv2.ImWrite(filePath, mat))
        {
            throw new IOException($"写入图像失败：{filePath}");
        }

        return Task.FromResult(filePath);
    }

    public Task<object?> LoadAsync(string artifactPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(artifactPath) || !File.Exists(artifactPath))
        {
            return Task.FromResult<object?>(null);
        }

        var mat = Cv2.ImRead(artifactPath, ImreadModes.Unchanged);
        if (mat.Empty())
        {
            mat.Dispose();
            return Task.FromResult<object?>(null);
        }

        return Task.FromResult<object?>(new OpenCvImagePayload(mat));
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars);
        return string.IsNullOrWhiteSpace(result) ? "item" : result;
    }
}
