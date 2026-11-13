// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Orchestration;

// A run stays active until it and every step are terminal, because a cancelled run can still own
// child jobs that reconcile must cancel. Only a run that is no longer active expires.
internal sealed class PostgresWorkflowRunStore(JobStoreDatabase database, ILeaseStore leases, IOptions<ControlPlaneRetentionOptions> retention)
    : IWorkflowRunStore, IExpiredRowSweep
{
    private const string LeaseKeyPrefix = "workflow-run:";
    private const string Live = "(active OR expires_at > now())";
    private const string Columns = "(run_id, workflow_id, active, created_at, expires_at, record)";
    private const string Values = "(@run_id, @workflow_id, @active, @created_at, now() + @retention, @record)";

    private readonly string _runs = database.Table("workflow_runs");

    public Task<bool> TryAcquireLeaseAsync(
        string operationId,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
        => leases.TryAcquireAsync(new LeaseClaim(LeaseKeyPrefix + operationId, ownerId), leaseDuration, cancellationToken);

    public Task<bool> RenewLeaseAsync(
        string operationId,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
        => leases.RenewAsync(new LeaseClaim(LeaseKeyPrefix + operationId, ownerId), leaseDuration, cancellationToken);

    public Task ReleaseLeaseAsync(
        string operationId,
        string ownerId,
        CancellationToken cancellationToken = default)
        => leases.ReleaseAsync(new LeaseClaim(LeaseKeyPrefix + operationId, ownerId), cancellationToken);

    // An expired run that the sweep has not reached yet is replaced, as if it were already gone.
    public Task<bool> TryCreateAsync(
        WorkflowRun run,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
        => WriteAsync(
            $"""
            INSERT INTO {_runs} AS stored {Columns} VALUES {Values}
            ON CONFLICT (run_id) DO UPDATE SET {Assignments}
            WHERE NOT stored.active AND stored.expires_at <= now()
            """,
            new RunWrite(run, ttl),
            cancellationToken);

    public async Task<WorkflowRun?> GetAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var found = await ReadAsync(
            $"SELECT record FROM {_runs} WHERE run_id = @key AND {Live}",
            runId,
            cancellationToken).ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    public Task SetAsync(
        WorkflowRun run,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
        => WriteAsync(
            $"INSERT INTO {_runs} {Columns} VALUES {Values} ON CONFLICT (run_id) DO UPDATE SET {Assignments}",
            new RunWrite(run, ttl),
            cancellationToken);

    public async Task<IReadOnlyList<WorkflowRun>> ListActiveAsync(CancellationToken cancellationToken = default)
        => await ReadAsync(
            $"SELECT record FROM {_runs} WHERE active ORDER BY created_at",
            key: null,
            cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<WorkflowRun>> ListByWorkflowAsync(
        string workflowId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        return await ReadAsync(
            $"SELECT record FROM {_runs} WHERE workflow_id = @key AND {Live} ORDER BY created_at DESC",
            workflowId,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"""
                    WITH expired AS (
                        SELECT run_id FROM {_runs}
                        WHERE NOT active AND expires_at <= now()
                        ORDER BY expires_at LIMIT @batch_size FOR UPDATE SKIP LOCKED)
                    DELETE FROM {_runs} AS run USING expired WHERE run.run_id = expired.run_id
                    """,
                    connection);
                command.Parameters.Add(new NpgsqlParameter("batch_size", NpgsqlDbType.Integer) { Value = batchSize });
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private const string Assignments =
        "workflow_id = EXCLUDED.workflow_id, active = EXCLUDED.active, created_at = EXCLUDED.created_at, "
        + "expires_at = EXCLUDED.expires_at, record = EXCLUDED.record";

    private Task<bool> WriteAsync(string statement, RunWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write.Run);
        return database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(statement, connection);
                command.Parameters.Add(new NpgsqlParameter("run_id", NpgsqlDbType.Text) { Value = write.Run.RunId });
                command.Parameters.Add(new NpgsqlParameter("workflow_id", NpgsqlDbType.Text) { Value = write.Run.WorkflowId });
                command.Parameters.Add(new NpgsqlParameter("active", NpgsqlDbType.Boolean) { Value = !IsReconcileComplete(write.Run) });
                command.Parameters.Add(new NpgsqlParameter("created_at", NpgsqlDbType.TimestampTz) { Value = write.Run.CreatedAt.ToUniversalTime() });
                command.Parameters.Add(new NpgsqlParameter("retention", NpgsqlDbType.Interval) { Value = write.Ttl ?? retention.Value.WorkflowRuns });
                command.Parameters.Add(new NpgsqlParameter("record", NpgsqlDbType.Json)
                {
                    Value = JsonSerializer.Serialize(write.Run, OrchestrationJsonContext.Default.WorkflowRun)
                });
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
            },
            StatementRepeat.NotAfterSend,
            cancellationToken);
    }

    private Task<List<WorkflowRun>> ReadAsync(string statement, string? key, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(statement, connection);
                if (key is not null)
                {
                    command.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = key });
                }

                var runs = new List<WorkflowRun>();
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    runs.Add(
                        JsonSerializer.Deserialize(reader.GetString(0), OrchestrationJsonContext.Default.WorkflowRun)
                        ?? throw new InvalidDataException("A stored workflow run record is empty."));
                }

                return runs;
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private static bool IsReconcileComplete(WorkflowRun run)
        => (run.Status is WorkflowRunStatus.Succeeded or WorkflowRunStatus.Failed or WorkflowRunStatus.Cancelled)
           && run.StepStates.All(step => step.Status is WorkflowStepStatus.Succeeded
               or WorkflowStepStatus.Failed
               or WorkflowStepStatus.Cancelled
               or WorkflowStepStatus.Skipped);

    private readonly record struct RunWrite(WorkflowRun Run, TimeSpan? Ttl);
}
