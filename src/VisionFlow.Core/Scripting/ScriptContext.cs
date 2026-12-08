namespace VisionFlow.Core.Scripting;

/// <summary>
/// C# 脚本节点的运行上下文：脚本通过它读取上游输入、写下游输出、记录日志与指标。
/// 该类型位于 Core，脚本编译时可直接引用。
/// </summary>
public sealed class ScriptContext
{
    private readonly List<string> _logs = new();

    public IReadOnlyDictionary<string, object?> Inputs { get; init; }
        = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, object?> Outputs { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, double> Metrics { get; } = new(StringComparer.OrdinalIgnoreCase);

    public CancellationToken CancellationToken { get; init; }

    public IReadOnlyList<string> Logs => _logs;

    /// <summary>
    /// 读取上游输入。返回 dynamic，脚本里可以直接访问运行时对象的属性，
    /// 例如 var value = ctx.GetInput("Value"); value.X。
    /// 需要强类型时使用 <see cref="GetInput{T}(string)"/>。
    /// </summary>
    public dynamic? GetInput(string port)
        => Inputs.TryGetValue(port, out var value) ? value : null;

    public T? GetInput<T>(string port)
    {
        if (!Inputs.TryGetValue(port, out var value) || value is null)
        {
            return default;
        }

        if (value is T typed)
        {
            return typed;
        }

        try
        {
            return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return default;
        }
    }

    public void SetOutput(string port, object? value)
    {
        if (!string.IsNullOrWhiteSpace(port))
        {
            Outputs[port] = value;
        }
    }

    public void SetMetric(string name, double value)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            Metrics[name] = value;
        }
    }

    public void LogInfo(string message) => AddLog("INFO", message);

    public void LogWarn(string message) => AddLog("WARN", message);

    public void LogError(string message) => AddLog("ERROR", message);

    public void ThrowIfCancellationRequested() => CancellationToken.ThrowIfCancellationRequested();

    private void AddLog(string level, string message)
    {
        _logs.Add($"[{level}] {message}");
    }
}
