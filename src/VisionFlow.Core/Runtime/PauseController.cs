namespace VisionFlow.Core.Runtime;

/// <summary>
/// 可复用的暂停闸门。Pause 后所有等待点阻塞，Resume 后放行；
/// 使用 TaskCompletionSource 实现，避免阻塞线程。
/// </summary>
public sealed class PauseController
{
    private readonly object _sync = new();
    private TaskCompletionSource<bool> _resumeSignal = CreateCompletedSignal();
    private bool _isPaused;

    public bool IsPaused
    {
        get { lock (_sync) return _isPaused; }
    }

    public event EventHandler<bool>? PauseStateChanged;

    public event EventHandler<string>? BreakpointHit;

    public void Pause()
    {
        var changed = false;

        lock (_sync)
        {
            if (!_isPaused)
            {
                _isPaused = true;
                _resumeSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                changed = true;
            }
        }

        if (changed)
        {
            PauseStateChanged?.Invoke(this, true);
        }
    }

    public void PauseAtBreakpoint(string nodeId, string nodeName)
    {
        BreakpointHit?.Invoke(this, $"{nodeId}|{nodeName}");
        Pause();
    }

    public void Resume()
    {
        TaskCompletionSource<bool>? signal = null;

        lock (_sync)
        {
            if (!_isPaused) return;
            _isPaused = false;
            signal = _resumeSignal;
        }

        signal?.TrySetResult(true);
        PauseStateChanged?.Invoke(this, false);
    }

    public async Task WaitIfPausedAsync(CancellationToken cancellationToken)
    {
        Task waitTask;
        lock (_sync)
        {
            if (!_isPaused) return;
            waitTask = _resumeSignal.Task;
        }

        await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Reset() => Resume();

    private static TaskCompletionSource<bool> CreateCompletedSignal()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult(true);
        return tcs;
    }
}
