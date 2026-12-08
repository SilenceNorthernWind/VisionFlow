using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VisionFlow.Core.Diagnostics;

/// <summary>一次系统资源采样快照，包含 Windows 整机与当前进程、GC、线程池和磁盘信息。</summary>
public sealed class SystemResourceSnapshot
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;

    public double SystemCpuPercent { get; init; }

    public double ProcessCpuPercent { get; init; }

    public double WorkingSetMb { get; init; }

    public double PrivateMemoryMb { get; init; }

    public double ManagedHeapMb { get; init; }

    public double GcHeapSizeMb { get; init; }

    public double GcFragmentedMb { get; init; }

    public double GcPauseTimePercent { get; init; }

    public int Gen0Collections { get; init; }

    public int Gen1Collections { get; init; }

    public int Gen2Collections { get; init; }

    public int ThreadPoolThreads { get; init; }

    public long PendingWorkItems { get; init; }

    public int ThreadCount { get; init; }

    public int HandleCount { get; init; }

    public double SystemMemoryUsedMb { get; init; }

    public double SystemMemoryTotalMb { get; init; }

    public double DiskFreeGb { get; init; }

    public double DiskTotalGb { get; init; }

    public double UptimeSeconds { get; init; }

    public string SystemCpuText => $"{SystemCpuPercent:0.0}%";

    public string ProcessCpuText => $"{ProcessCpuPercent:0.0}%";

    public string WorkingSetText => $"{WorkingSetMb:0.0} MB";

    public string ManagedHeapText => $"{ManagedHeapMb:0.0} MB";

    public string GcHeapText => $"{GcHeapSizeMb:0.0} MB";

    public string GcCollectionsText => $"{Gen0Collections} / {Gen1Collections} / {Gen2Collections}";

    public string ThreadPoolText => $"{ThreadPoolThreads} 线程 · {PendingWorkItems} 排队";

    public string SystemMemoryText => $"{SystemMemoryUsedMb:0} / {SystemMemoryTotalMb:0} MB";

    public string DiskText => $"{DiskFreeGb:0.0} / {DiskTotalGb:0.0} GB";

    public string PauseText => $"{GcPauseTimePercent:0.00}%";
}

/// <summary>内存趋势分析结果，用于发现持续增长（疑似泄漏）。</summary>
public sealed class MemoryTrend
{
    public double BaselineMb { get; init; }

    public double CurrentMb { get; init; }

    public double DeltaMb => CurrentMb - BaselineMb;

    public double ElapsedSeconds { get; init; }

    public double SlopeMbPerMinute { get; init; }

    public int Gen2Delta { get; init; }

    public bool Suspicious { get; init; }

    public string Summary => ElapsedSeconds < 5
        ? "采样时间不足，先运行一段时间再分析。"
        : Suspicious
            ? $"托管内存持续增长：{DeltaMb:+0.0;-0.0} MB / {ElapsedSeconds:0}s（{SlopeMbPerMinute:0.00} MB/min），建议检查事件订阅、静态缓存与未释放的图像。"
            : $"托管内存平稳：{DeltaMb:+0.0;-0.0} MB / {ElapsedSeconds:0}s。";
}

/// <summary>系统资源与 GC 监控服务。由依赖注入注册为单例，UI 与引擎共用同一份历史。</summary>
public interface ISystemResourceMonitor
{
    SystemResourceSnapshot? Latest { get; }

    IReadOnlyList<SystemResourceSnapshot> History { get; }

    SystemResourceSnapshot Sample();

    void ResetBaseline();

    MemoryTrend AnalyzeTrend();
}

/// <summary>
/// BCL 实现：进程/整机 CPU、物理内存、磁盘、GC 堆与暂停、线程池、句柄。
/// 不依赖性能计数器与第三方包，断网环境也能运行。
/// </summary>
public sealed class SystemResourceMonitor : ISystemResourceMonitor
{
    private const int MaxHistory = 240;

    private readonly object _gate = new();
    private readonly Queue<SystemResourceSnapshot> _history = new();
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private long _lastTimestamp;
    private TimeSpan _lastProcessCpu;
    private long _lastIdle;
    private long _lastKernel;
    private long _lastUser;

    private long _baselineManagedBytes;
    private TimeSpan _baselineElapsed;
    private int _baselineGen2;

    public SystemResourceSnapshot? Latest { get; private set; }

    public IReadOnlyList<SystemResourceSnapshot> History
    {
        get
        {
            lock (_gate)
            {
                return _history.ToList();
            }
        }
    }

    public SystemResourceSnapshot Sample()
    {
        var timestamp = Stopwatch.GetTimestamp();
        var elapsedMs = _lastTimestamp == 0
            ? 0
            : (timestamp - _lastTimestamp) * 1000d / Stopwatch.Frequency;
        var elapsedSeconds = elapsedMs / 1000d;

        _process.Refresh();
        var processCpu = _process.TotalProcessorTime;
        var processCpuPercent = elapsedMs > 1
            ? Math.Clamp((processCpu - _lastProcessCpu).TotalMilliseconds / elapsedMs / Environment.ProcessorCount * 100d, 0, 100)
            : 0;

        var systemCpuPercent = ReadSystemCpu(elapsedSeconds);

        var managed = GC.GetTotalMemory(false);
        var gcInfo = GC.GetGCMemoryInfo();
        var memory = ReadMemoryStatus();
        var disk = ReadDisk();

        var snapshot = new SystemResourceSnapshot
        {
            Timestamp = DateTimeOffset.Now,
            SystemCpuPercent = systemCpuPercent,
            ProcessCpuPercent = processCpuPercent,
            WorkingSetMb = _process.WorkingSet64 / 1024d / 1024d,
            PrivateMemoryMb = _process.PrivateMemorySize64 / 1024d / 1024d,
            ManagedHeapMb = managed / 1024d / 1024d,
            GcHeapSizeMb = gcInfo.HeapSizeBytes / 1024d / 1024d,
            GcFragmentedMb = gcInfo.FragmentedBytes / 1024d / 1024d,
            GcPauseTimePercent = gcInfo.PauseTimePercentage,
            Gen0Collections = GC.CollectionCount(0),
            Gen1Collections = GC.CollectionCount(1),
            Gen2Collections = GC.CollectionCount(2),
            ThreadPoolThreads = ThreadPool.ThreadCount,
            PendingWorkItems = ThreadPool.PendingWorkItemCount,
            ThreadCount = _process.Threads.Count,
            HandleCount = _process.HandleCount,
            SystemMemoryUsedMb = memory.UsedMb,
            SystemMemoryTotalMb = memory.TotalMb,
            DiskFreeGb = disk.FreeGb,
            DiskTotalGb = disk.TotalGb,
            UptimeSeconds = _clock.Elapsed.TotalSeconds
        };

        lock (_gate)
        {
            Latest = snapshot;
            _history.Enqueue(snapshot);
            while (_history.Count > MaxHistory)
            {
                _history.Dequeue();
            }
        }

        _lastTimestamp = timestamp;
        _lastProcessCpu = processCpu;
        return snapshot;
    }

    public void ResetBaseline()
    {
        lock (_gate)
        {
            _baselineManagedBytes = GC.GetTotalMemory(false);
            _baselineElapsed = _clock.Elapsed;
            _baselineGen2 = GC.CollectionCount(2);
        }
    }

    public MemoryTrend AnalyzeTrend()
    {
        long baselineBytes;
        TimeSpan baselineElapsed;
        int baselineGen2;
        lock (_gate)
        {
            baselineBytes = _baselineManagedBytes;
            baselineElapsed = _baselineElapsed;
            baselineGen2 = _baselineGen2;
        }

        if (baselineBytes == 0)
        {
            ResetBaseline();
            baselineBytes = _baselineManagedBytes;
            baselineElapsed = _baselineElapsed;
            baselineGen2 = _baselineGen2;
        }

        var current = GC.GetTotalMemory(false);
        var elapsedSeconds = Math.Max(0, (_clock.Elapsed - baselineElapsed).TotalSeconds);
        var deltaMb = (current - baselineBytes) / 1024d / 1024d;
        var slope = elapsedSeconds > 1 ? deltaMb / (elapsedSeconds / 60d) : 0;

        // 阈值同时看增速与绝对增量，避免刚启动时的正常爬升被误报。
        var suspicious = elapsedSeconds >= 30 && slope > 2 && deltaMb > 32;

        return new MemoryTrend
        {
            BaselineMb = baselineBytes / 1024d / 1024d,
            CurrentMb = current / 1024d / 1024d,
            ElapsedSeconds = elapsedSeconds,
            SlopeMbPerMinute = slope,
            Gen2Delta = GC.CollectionCount(2) - baselineGen2,
            Suspicious = suspicious
        };
    }

    private double ReadSystemCpu(double elapsedSeconds)
    {
        if (elapsedSeconds <= 0.05 || !NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return 0;
        }

        var idleDelta = idle - _lastIdle;
        var kernelDelta = kernel - _lastKernel;
        var userDelta = user - _lastUser;

        _lastIdle = idle;
        _lastKernel = kernel;
        _lastUser = user;

        var total = kernelDelta + userDelta;
        if (total <= 0)
        {
            return 0;
        }

        var busy = total - idleDelta;
        return Math.Clamp(busy * 100d / total, 0, 100);
    }

    private static (double UsedMb, double TotalMb) ReadMemoryStatus()
    {
        try
        {
            var status = new NativeMethods.MemoryStatus { Length = (uint)Marshal.SizeOf<NativeMethods.MemoryStatus>() };
            if (NativeMethods.GlobalMemoryStatusEx(ref status))
            {
                var total = status.TotalPhys / 1024d / 1024d;
                var available = status.AvailPhys / 1024d / 1024d;
                return (total - available, total);
            }
        }
        catch
        {
            // 读取失败时退化为托管堆信息。
        }

        var managed = GC.GetTotalMemory(false) / 1024d / 1024d;
        return (managed, managed);
    }

    private static (double FreeGb, double TotalGb) ReadDisk()
    {
        try
        {
            var root = Path.GetPathRoot(AppContext.BaseDirectory);
            if (string.IsNullOrWhiteSpace(root))
            {
                return (0, 0);
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return (0, 0);
            }

            return (drive.AvailableFreeSpace / 1024d / 1024d / 1024d,
                drive.TotalSize / 1024d / 1024d / 1024d);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MemoryStatus
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);
    }
}
