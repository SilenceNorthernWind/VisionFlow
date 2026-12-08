using System.Text.Json;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Models;
using VisionFlow.Data.Storage;

namespace VisionFlow.Data.Repositories;

public sealed class SqliteRunHistoryRepository : IRunHistoryRepository
{
    private readonly SqliteDatabase _database;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    public SqliteRunHistoryRepository(SqliteDatabase database)
    {
        _database = database;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
        => _database.InitializeAsync(cancellationToken);

    public async Task SaveAsync(RunSummary summary, CancellationToken cancellationToken = default)
    {
        await using var connection = _database.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO Runs (RunId, WorkflowId, WorkflowName, Status, StartedAt, FinishedAt, DurationMs, Error)
                VALUES ($runId, $workflowId, $workflowName, $status, $startedAt, $finishedAt, $durationMs, $error)
                ON CONFLICT(RunId) DO UPDATE SET
                    Status = excluded.Status,
                    FinishedAt = excluded.FinishedAt,
                    DurationMs = excluded.DurationMs,
                    Error = excluded.Error;
                """;
            command.Parameters.AddWithValue("$runId", summary.RunId);
            command.Parameters.AddWithValue("$workflowId", summary.WorkflowId);
            command.Parameters.AddWithValue("$workflowName", summary.WorkflowName);
            command.Parameters.AddWithValue("$status", summary.Status.ToString());
            command.Parameters.AddWithValue("$startedAt", summary.StartedAt.ToString("O"));
            command.Parameters.AddWithValue("$finishedAt", summary.FinishedAt.ToString("O"));
            command.Parameters.AddWithValue("$durationMs", summary.DurationMs);
            command.Parameters.AddWithValue("$error", (object?)summary.Error ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM RunNodes WHERE RunId = $runId;";
            deleteCommand.Parameters.AddWithValue("$runId", summary.RunId);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var node in summary.Nodes)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO RunNodes (RunId, NodeId, NodeName, TypeKey, Status, DurationMs, Error, MetricsJson)
                VALUES ($runId, $nodeId, $nodeName, $typeKey, $status, $durationMs, $error, $metricsJson);
                """;
            command.Parameters.AddWithValue("$runId", summary.RunId);
            command.Parameters.AddWithValue("$nodeId", node.NodeId);
            command.Parameters.AddWithValue("$nodeName", node.NodeName);
            command.Parameters.AddWithValue("$typeKey", node.TypeKey);
            command.Parameters.AddWithValue("$status", node.Status.ToString());
            command.Parameters.AddWithValue("$durationMs", node.DurationMs);
            command.Parameters.AddWithValue("$error", (object?)node.Error ?? DBNull.Value);
            command.Parameters.AddWithValue("$metricsJson", JsonSerializer.Serialize(node.Metrics, _jsonOptions));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        transaction.Commit();
    }

    public async Task<IReadOnlyList<RunSummary>> ListAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        var result = new List<RunSummary>();

        await using var connection = _database.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT RunId, WorkflowId, WorkflowName, Status, StartedAt, FinishedAt, DurationMs, Error
            FROM Runs
            ORDER BY StartedAt DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(ReadRun(reader));
        }

        await reader.CloseAsync().ConfigureAwait(false);

        foreach (var run in result)
        {
            run.Nodes = await LoadNodesAsync(connection, run.RunId, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<RunSummary?> GetAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = _database.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        RunSummary? run = null;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT RunId, WorkflowId, WorkflowName, Status, StartedAt, FinishedAt, DurationMs, Error
                FROM Runs WHERE RunId = $runId LIMIT 1;
                """;
            command.Parameters.AddWithValue("$runId", runId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                run = ReadRun(reader);
            }
        }

        if (run is null) return null;

        run.Nodes = await LoadNodesAsync(connection, runId, cancellationToken).ConfigureAwait(false);
        return run;
    }

    private async Task<List<NodeRunSummary>> LoadNodesAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string runId,
        CancellationToken cancellationToken)
    {
        var nodes = new List<NodeRunSummary>();

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT NodeId, NodeName, TypeKey, Status, DurationMs, Error, MetricsJson
            FROM RunNodes WHERE RunId = $runId;
            """;
        command.Parameters.AddWithValue("$runId", runId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var metricsJson = reader.IsDBNull(6) ? null : reader.GetString(6);
            var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(metricsJson))
            {
                try
                {
                    metrics = JsonSerializer.Deserialize<Dictionary<string, double>>(metricsJson, _jsonOptions)
                              ?? metrics;
                }
                catch
                {
                    // 忽略损坏的指标数据。
                }
            }

            nodes.Add(new NodeRunSummary
            {
                NodeId = reader.GetString(0),
                NodeName = reader.GetString(1),
                TypeKey = reader.GetString(2),
                Status = Enum.TryParse<NodeRunStatus>(reader.GetString(3), out var status) ? status : NodeRunStatus.Idle,
                DurationMs = reader.GetDouble(4),
                Error = reader.IsDBNull(5) ? null : reader.GetString(5),
                Metrics = metrics
            });
        }

        return nodes;
    }

    private static RunSummary ReadRun(Microsoft.Data.Sqlite.SqliteDataReader reader)
        => new()
        {
            RunId = reader.GetString(0),
            WorkflowId = reader.GetString(1),
            WorkflowName = reader.GetString(2),
            Status = Enum.TryParse<RunStatus>(reader.GetString(3), out var status) ? status : RunStatus.Idle,
            StartedAt = DateTimeOffset.TryParse(reader.GetString(4), out var started) ? started : DateTimeOffset.MinValue,
            FinishedAt = DateTimeOffset.TryParse(reader.GetString(5), out var finished) ? finished : DateTimeOffset.MinValue,
            DurationMs = reader.GetDouble(6),
            Error = reader.IsDBNull(7) ? null : reader.GetString(7)
        };
}
