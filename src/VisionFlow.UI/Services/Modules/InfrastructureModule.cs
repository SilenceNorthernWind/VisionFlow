using System.IO;
using Prism.Ioc;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Diagnostics;
using VisionFlow.Data.Logging;
using VisionFlow.Data.Repositories;
using VisionFlow.Data.Storage;
using VisionFlow.UI.Services;

namespace VisionFlow.UI.Services.Modules;

/// <summary>基础设施切片：日志、SQLite、存储与主题。</summary>
public sealed class InfrastructureModule : IVisionFlowModule
{
    public string Name => "基础设施";

    public int Order => 10;

    public void Register(IContainerRegistry registry)
    {
        UiLogAppender appender;
        try
        {
            appender = Log4NetBootstrapper.Initialize(AppPaths.Logs);
        }
        catch
        {
            appender = new UiLogAppender();
        }

        registry.RegisterInstance(appender);

        var databasePath = SafePath(() => AppPaths.DatabaseFile, Path.Combine("visionflow.db"));
        var checkpointDirectory = SafeDirectory(() => AppPaths.Checkpoints, "checkpoints");
        var artifactDirectory = SafeDirectory(() => AppPaths.Artifacts, "artifacts");

        var database = new SqliteDatabase(databasePath);
        try
        {
            database.InitializeAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // 数据目录不可写时，运行历史与流程库降级为不可用，但不阻止启动。
        }

        registry.RegisterInstance(database);
        registry.RegisterInstance<IWorkflowRepository>(new SqliteWorkflowRepository(database));
        registry.RegisterInstance<IRunHistoryRepository>(new SqliteRunHistoryRepository(database));
        registry.RegisterInstance<ICheckpointStore>(new FileCheckpointStore(checkpointDirectory));
        registry.RegisterInstance(new JsonWorkflowStore());

        registry.RegisterSingleton<ThemeService>();
        registry.RegisterSingleton<ISystemResourceMonitor, SystemResourceMonitor>();
        registry.RegisterInstance(LocalizationService.Instance);
    }

    private static string SafePath(Func<string> factory, string fallback)
    {
        try
        {
            return factory();
        }
        catch
        {
            var directory = Path.Combine(Path.GetTempPath(), "VisionFlow");
            Directory.CreateDirectory(directory);
            return Path.Combine(directory, fallback);
        }
    }

    private static string SafeDirectory(Func<string> factory, string fallbackName)
    {
        try
        {
            return factory();
        }
        catch
        {
            var directory = Path.Combine(Path.GetTempPath(), "VisionFlow", fallbackName);
            Directory.CreateDirectory(directory);
            return directory;
        }
    }
}
