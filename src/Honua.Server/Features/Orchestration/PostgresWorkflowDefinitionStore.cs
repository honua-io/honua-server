// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Orchestration;

internal sealed partial class PostgresWorkflowDefinitionStore(ControlPlaneStorage storage) : IWorkflowDefinitionStore
{
    private readonly string _definitions = storage.Database.Table("workflow_definitions");
    private readonly string _schedules = storage.Database.Table("workflow_schedule_cursors");
    private readonly string _triggers = storage.Database.Table("workflow_trigger_cursors");

    public Task<WorkflowDefinition?> GetAsync(string workflowId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        return storage.Database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"SELECT record::text FROM {_definitions} WHERE workflow_id = @id", connection);
            command.Parameters.AddWithValue("id", workflowId);
            return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is string payload ? Decode(payload) : null;
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    public Task<bool> TryCreateAsync(WorkflowDefinition definition, CancellationToken cancellationToken = default)
        => WriteAsync($"""
            INSERT INTO {_definitions} (workflow_id, record) VALUES (@id, @record)
            ON CONFLICT (workflow_id) DO NOTHING
            """, definition, cancellationToken);

    public async Task SetAsync(WorkflowDefinition definition, CancellationToken cancellationToken = default)
        => await WriteAsync($"""
            INSERT INTO {_definitions} (workflow_id, record) VALUES (@id, @record)
            ON CONFLICT (workflow_id) DO UPDATE SET record = excluded.record
            """, definition, cancellationToken).ConfigureAwait(false);

    public Task<bool> DeleteAsync(string workflowId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        return storage.Database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = DeleteCommand(workflowId);
            command.Connection = connection;
            return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is string;
        }, StatementRepeat.NotAfterSend, cancellationToken);
    }

    public Task<bool> TryReplaceAsync(
        WorkflowDefinition expected,
        WorkflowDefinition? replacement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return storage.Database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            await using var read = new NpgsqlCommand(
                $"SELECT record::text FROM {_definitions} WHERE workflow_id = @id FOR UPDATE", connection, transaction);
            read.Parameters.AddWithValue("id", expected.WorkflowId);
            if (await read.ExecuteScalarAsync(token).ConfigureAwait(false) is not string payload
                || Decode(payload) is not { } stored
                || (stored.CreatedAt, stored.UpdatedAt) != (expected.CreatedAt, expected.UpdatedAt))
            {
                return false;
            }

            await using var change = replacement is null
                ? DeleteCommand(expected.WorkflowId)
                : WriteCommand($"UPDATE {_definitions} SET record = @record WHERE workflow_id = @id", replacement);
            change.Connection = connection;
            change.Transaction = transaction;
            await change.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
            return true;
        }, StatementRepeat.NotAfterSend, cancellationToken);
    }

    public Task<IReadOnlyList<WorkflowDefinition>> ListAsync(CancellationToken cancellationToken = default)
        => storage.Database.ExecuteAsync<IReadOnlyList<WorkflowDefinition>>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"SELECT record::text FROM {_definitions}", connection);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var definitions = new List<WorkflowDefinition>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                definitions.Add(Decode(reader.GetString(0)));
            }

            return definitions.OrderBy(definition => definition.Name, StringComparer.Ordinal).ToArray();
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public async Task<IReadOnlyList<WorkflowDefinition>> ListScheduledAsync(CancellationToken cancellationToken = default)
        => (await ListAsync(cancellationToken).ConfigureAwait(false))
            .Where(definition => definition.Trigger is { Kind: WorkflowTriggerKind.Cron, Enabled: true }
                && !string.IsNullOrWhiteSpace(definition.Trigger.CronExpression)).ToArray();

    public async Task<IReadOnlyList<WorkflowDefinition>> ListEventTriggeredAsync(CancellationToken cancellationToken = default)
        => (await ListAsync(cancellationToken).ConfigureAwait(false))
            .Where(definition => definition.Trigger is { Enabled: true } trigger
                && trigger.Kind is WorkflowTriggerKind.ChangeFeed or WorkflowTriggerKind.ObjectStore).ToArray();

    private Task<bool> WriteAsync(string sql, WorkflowDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.WorkflowId);
        return storage.Database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = WriteCommand(sql, definition);
            command.Connection = connection;
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
        }, StatementRepeat.NotAfterSend, cancellationToken);
    }

    private NpgsqlCommand WriteCommand(string sql, WorkflowDefinition definition)
        => new(sql)
        {
            Parameters =
            {
                new NpgsqlParameter("id", definition.WorkflowId),
                new NpgsqlParameter("record", NpgsqlDbType.Jsonb)
                {
                    Value = WorkflowJsonb.Serialize(Seal(definition), OrchestrationJsonContext.Default.WorkflowDefinition)
                }
            }
        };

    private NpgsqlCommand DeleteCommand(string workflowId)
        => new($"""
            WITH schedules AS (DELETE FROM {_schedules} WHERE workflow_id = @id),
                 triggers AS (DELETE FROM {_triggers} WHERE workflow_id = @id)
            DELETE FROM {_definitions} WHERE workflow_id = @id RETURNING workflow_id
            """)
        {
            Parameters = { new NpgsqlParameter("id", workflowId) }
        };

    private WorkflowDefinition Decode(string payload)
    {
        var definition = JsonSerializer.Deserialize(payload, OrchestrationJsonContext.Default.WorkflowDefinition)
            ?? throw new JsonException("Invalid workflow definition record.");
        var secrets = storage.Database.Secrets;
        if (definition.AuthorSecurityContext is not { } author)
        {
            return definition;
        }

        return ExecutionJobSubmitterSeal.Verifies(secrets, Binding(definition), new StoredSnapshot(author, definition.AuthorSecurityContextSeal))
            ? definition with { AuthorSecurityContextSeal = null }
            : definition with { AuthorSecurityContext = null, UnverifiedAuthorSecurityContext = author };
    }

    // The author snapshot is sealed on write; a snapshot this node could not verify goes back unchanged.
    private WorkflowDefinition Seal(WorkflowDefinition definition)
    {
        var secrets = storage.Database.Secrets;
        if (definition.AuthorSecurityContext is { } author)
        {
            return definition with { AuthorSecurityContextSeal = ExecutionJobSubmitterSeal.SealSnapshot(secrets, Binding(definition), author) };
        }

        return definition.UnverifiedAuthorSecurityContext is { } unverified
            ? definition with { AuthorSecurityContext = unverified }
            : definition with { AuthorSecurityContextSeal = null };
    }

    // The author snapshot is bound to the workflow and the steps and trigger it was published with.
    private static string Binding(WorkflowDefinition definition)
        => JobSecurityContextDigest.Binding(
            "honua.workflow-definition.author.v1",
            definition.WorkflowId,
            JobSecurityContextDigest.CanonicalJson(
                JsonSerializer.Serialize(definition.Steps, OrchestrationJsonContext.Default.IReadOnlyListWorkflowStepDefinition)),
            definition.Trigger is null
                ? null
                : JobSecurityContextDigest.CanonicalJson(JsonSerializer.Serialize(definition.Trigger, OrchestrationJsonContext.Default.WorkflowTrigger)));
}
