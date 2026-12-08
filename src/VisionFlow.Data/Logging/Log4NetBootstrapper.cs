using System.Reflection;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Layout;
using log4net.Repository.Hierarchy;

namespace VisionFlow.Data.Logging;

/// <summary>log4net 代码化配置：滚动文件 + UI 内存转发。</summary>
public static class Log4NetBootstrapper
{
    private static UiLogAppender? _uiAppender;
    private static readonly object Sync = new();

    public static UiLogAppender Initialize(string? logDirectory = null, string minimumLevel = "DEBUG")
    {
        lock (Sync)
        {
            if (_uiAppender is not null)
            {
                return _uiAppender;
            }

            var directory = string.IsNullOrWhiteSpace(logDirectory) ? Storage.AppPaths.Logs : logDirectory;
            Directory.CreateDirectory(directory);

            var entryAssembly = Assembly.GetEntryAssembly() ?? typeof(Log4NetBootstrapper).Assembly;
            var hierarchy = (Hierarchy)LogManager.GetRepository(entryAssembly);

            var layout = new PatternLayout
            {
                ConversionPattern = "%date{yyyy-MM-dd HH:mm:ss.fff} [%level] %logger - %message%newline%exception"
            };
            layout.ActivateOptions();

            var fileAppender = new RollingFileAppender
            {
                Name = "VisionFlowFile",
                File = Path.Combine(directory, "visionflow.log"),
                AppendToFile = true,
                RollingStyle = RollingFileAppender.RollingMode.Size,
                MaximumFileSize = "10MB",
                MaxSizeRollBackups = 10,
                StaticLogFileName = true,
                LockingModel = new FileAppender.MinimalLock(),
                Layout = layout,
                Threshold = Level.Debug
            };
            fileAppender.ActivateOptions();

            _uiAppender = new UiLogAppender { Name = "VisionFlowUi", Threshold = Level.Debug };
            _uiAppender.ActivateOptions();

            hierarchy.Root.AddAppender(fileAppender);
            hierarchy.Root.AddAppender(_uiAppender);
            hierarchy.Root.Level = string.Equals(minimumLevel, "DEBUG", StringComparison.OrdinalIgnoreCase)
                ? Level.Debug
                : Level.Info;
            hierarchy.Configured = true;

            var logger = LogManager.GetLogger(entryAssembly, "VisionFlow");
            logger.Info("log4net 日志系统已启动。");
            logger.Info($"日志目录：{directory}");

            return _uiAppender;
        }
    }

    public static ILog GetLogger(string name)
    {
        var entryAssembly = Assembly.GetEntryAssembly() ?? typeof(Log4NetBootstrapper).Assembly;
        return LogManager.GetLogger(entryAssembly, name);
    }
}
