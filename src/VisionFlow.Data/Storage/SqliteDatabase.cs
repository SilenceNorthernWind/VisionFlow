using Microsoft.Data.Sqlite;

namespace VisionFlow.Data.Storage;

/// <summary>SQLite 连接与建表。工作流定义以 JSON 文本存储，运行记录字段化存储。</summary>
public sealed class SqliteDatabase
{
    public SqliteDatabase(string? databasePath = null)
    {
        DatabasePath = string.IsNullOrWhiteSpace(databasePath) ? AppPaths.DatabaseFile : databasePath;
        var directory = Path.GetDirectoryName(Path.GetFullPath(DatabasePath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public string DatabasePath { get; }

    public string ConnectionString { get; }

    public SqliteConnection CreateConnection() => new(ConnectionString);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;

            CREATE TABLE IF NOT EXISTS Workflows (
                Id          TEXT PRIMARY KEY,
                Name        TEXT NOT NULL,
                Json        TEXT NOT NULL,
                UpdatedAt   TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Runs (
                RunId       TEXT PRIMARY KEY,
                WorkflowId  TEXT NOT NULL,
                WorkflowName TEXT NOT NULL,
                Status      TEXT NOT NULL,
                StartedAt   TEXT NOT NULL,
                FinishedAt  TEXT NOT NULL,
                DurationMs  REAL NOT NULL,
                Error       TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS RunNodes (
                RunId       TEXT NOT NULL,
                NodeId      TEXT NOT NULL,
                NodeName    TEXT NOT NULL,
                TypeKey     TEXT NOT NULL,
                Status      TEXT NOT NULL,
                DurationMs  REAL NOT NULL,
                Error       TEXT NULL,
                MetricsJson TEXT NULL,
                PRIMARY KEY (RunId, NodeId)
            );

            CREATE INDEX IF NOT EXISTS IX_Runs_StartedAt ON Runs(StartedAt DESC);
            """;

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
