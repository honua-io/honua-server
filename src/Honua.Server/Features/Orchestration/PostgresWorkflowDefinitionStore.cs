// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Orchestration;

// Definitions are rows of workflow_definitions; schedule and trigger cursors are rows of
// stream_cursors and fire claims are lease rows (PostgresWorkflowDefinitionStore.Cursors.cs).
internal sealed partial class PostgresWorkflowDefinitionStore(JobStoreDatabase database, ILeaseStore leases)
    : IWorkflowDefinitionStore
{
    internal const string ChangeFeedCursorKind = "change-feed";

    internal const string ObjectStoreCursorKind = "object-store";

    private readonly string _definitions = database.Table("workflow_definitions");

    public async Task<WorkflowDefinition?> GetAsync(string workflowId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        var found = await ReadAsync(
            $"SELECT record FROM {_definitions} WHERE workflow_id = @workflow_id",
            workflowId,
            cancellationToken).ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    public Task<bool> TryCreateAsync(WorkflowDefinition definition, CancellationToken cancellationToken = default)
        => WriteAsync(
            $"""
            INSERT INTO {_definitions} (workflow_id, name, record) VALUES (@workflow_id, @name, @record)
            ON CONFLICT (workflow_id) DO NOTHING
            """,
            definition,
            cancellationToken);

    public Task SetAsync(WorkflowDefinition definition, CancellationToken cancellationToken = default)
        => WriteAsync(
            $"""
            INSERT INTO {_definitions} (workflow_id, name, record) VALUES (@workflow_id, @name, @record)
            ON CONFLICT (workflow_id) DO UPDATE SET name = EXCLUDED.name, record = EXCLUDED.record
            """,
            definition,
            cancellationToken);

    public async Task<IReadOnlyList<WorkflowDefinition>> ListAsync(CancellationToken cancellationToken = default)
        => await ReadAsync(
            $"SELECT record FROM {_definitions} ORDER BY name, workflow_id",
            workflowId: null,
            cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<WorkflowDefinition>> ListScheduledAsync(CancellationToken cancellationToken = default)
    {
        var all = await ListAsync(cancellationToken).ConfigureAwait(false);
        return all
            .Where(def => def.Trigger is { Kind: WorkflowTriggerKind.Cron, Enabled: true }
                          && !string.IsNullOrWhiteSpace(def.Trigger.CronExpression))
            .ToArray();
    }

    public async Task<IReadOnlyList<WorkflowDefinition>> ListEventTriggeredAsync(CancellationToken cancellationToken = default)
    {
        var all = await ListAsync(cancellationToken).ConfigureAwait(false);
        return all
            .Where(def => def.Trigger is { Enabled: true } trigger
                          && trigger.Kind is WorkflowTriggerKind.ChangeFeed or WorkflowTriggerKind.ObjectStore)
            .ToArray();
    }

    // The cursors go with the definition, so a later definition with the same id starts from no
    // fire history. Claims key off the occurrence and expire on their own.
    public Task<bool> DeleteAsync(string workflowId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        return database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"""
                    WITH removed AS (DELETE FROM {_definitions} WHERE workflow_id = @workflow_id RETURNING 1),
                    cursors AS (DELETE FROM {_cursors} WHERE cursor_key = ANY(@cursor_keys))
                    SELECT count(*) FROM removed
                    """,
                    connection);
                command.Parameters.Add(new NpgsqlParameter("workflow_id", NpgsqlDbType.Text) { Value = workflowId });
                command.Parameters.Add(new NpgsqlParameter("cursor_keys", NpgsqlDbType.Array | NpgsqlDbType.Text)
                {
                    Value = CursorKeysOf(workflowId)
                });
                return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))! == 1;
            },
            StatementRepeat.NotAfterSend,
            cancellationToken);
    }

    private Task<bool> WriteAsync(string statement, WorkflowDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(statement, connection);
                command.Parameters.Add(new NpgsqlParameter("workflow_id", NpgsqlDbType.Text) { Value = definition.WorkflowId });
                command.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = definition.Name });
                command.Parameters.Add(new NpgsqlParameter("record", NpgsqlDbType.Json)
                {
                    Value = JsonSerializer.Serialize(definition, OrchestrationJsonContext.Default.WorkflowDefinition)
                });
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
            },
            StatementRepeat.NotAfterSend,
            cancellationToken);
    }

    private Task<List<WorkflowDefinition>> ReadAsync(
        string statement,
        string? workflowId,
        CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(statement, connection);
                if (workflowId is not null)
                {
                    command.Parameters.Add(new NpgsqlParameter("workflow_id", NpgsqlDbType.Text) { Value = workflowId });
                }

                var definitions = new List<WorkflowDefinition>();
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    definitions.Add(
                        JsonSerializer.Deserialize(reader.GetString(0), OrchestrationJsonContext.Default.WorkflowDefinition)
                        ?? throw new InvalidDataException("A stored workflow definition record is empty."));
                }

                return definitions;
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);
}
