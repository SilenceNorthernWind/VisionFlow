using System.Text.Json;
using Microsoft.Data.Sqlite;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Models;
using VisionFlow.Data.Storage;

namespace VisionFlow.Data.Repositories;

public sealed class SqliteWorkflowRepository : IWorkflowRepository
{
    private readonly SqliteDatabase _database;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public SqliteWorkflowRepository(SqliteDatabase database)
    {
        _database = database;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
        => _database.InitializeAsync(cancellationToken);

    public async Task SaveAsync(WorkflowDefinition workflow, CancellationToken cancellationToken = default)
    {
        workflow.UpdatedAt = DateTimeOffset.Now;
        var json = JsonSerializer.Serialize(workflow, _jsonOptions);

        await using var connection = _database.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Workflows (Id, Name, Json, UpdatedAt)
            VALUES ($id, $name, $json, $updatedAt)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                Json = excluded.Json,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$id", workflow.Id);
        command.Parameters.AddWithValue("$name", workflow.Name);
        command.Parameters.AddWithValue("$json", json);
        command.Parameters.AddWithValue("$updatedAt", workflow.UpdatedAt.ToString("O"));

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowDefinition?> GetAsync(string workflowId, CancellationToken cancellationToken = default)
    {
        await using var connection = _database.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Json FROM Workflows WHERE Id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", workflowId);

        var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<WorkflowDefinition>(json, _jsonOptions);
    }

    public async Task<IReadOnlyList<WorkflowSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<WorkflowSummary>();

        await using var connection = _database.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Name, Json, UpdatedAt FROM Workflows ORDER BY UpdatedAt DESC;";

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetString(0);
            var name = reader.GetString(1);
            var json = reader.GetString(2);
            var updatedAt = reader.GetString(3);

            var nodeCount = 0;
            try
            {
                var workflow = JsonSerializer.Deserialize<WorkflowDefinition>(json, _jsonOptions);
                nodeCount = workflow?.Nodes.Count ?? 0;
            }
            catch
            {
                // 列表页不因单条数据损坏而失败。
            }

            result.Add(new WorkflowSummary
            {
                Id = id,
                Name = name,
                NodeCount = nodeCount,
                UpdatedAt = DateTimeOffset.TryParse(updatedAt, out var parsed) ? parsed : DateTimeOffset.MinValue
            });
        }

        return result;
    }

    public async Task DeleteAsync(string workflowId, CancellationToken cancellationToken = default)
    {
        await using var connection = _database.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Workflows WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", workflowId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
