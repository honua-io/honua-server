// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Honua.ControlPlane;

internal interface IRestoredControlPlaneMirror
{
    Task<bool> CopyToRestoredAsync(RestoredControlPlaneState state, CancellationToken cancellationToken);
}

internal sealed record RestoredDeployStart
{
    public required OperationGatewayRequest Request { get; init; }
    public required string Payload { get; init; }
    public required int ExpectedSchema { get; init; }
    public required string RestoredHostHash { get; init; }
}

internal static class RestoredControlPlaneMirrorWorkflow
{
    internal static async Task<WorkflowOperationRecord?> SaveCheckpointAsync(
        IWorkflowOperationStore store,
        WorkflowOperationRecord record,
        (string Phase, string WorkflowId, int ExpectedSchema, string RestoredHostHash) target)
    {
        var statusText = target.Phase == "mirroring-restored"
            ? "Mirroring restore state to the restored database."
            : "Waiting for prior image and its protection window.";
        var checkpoint = record with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = statusText,
            PreMigrationRestore = record.PreMigrationRestore! with
            {
                Phase = target.Phase,
                DeployOperationId = target.WorkflowId,
                ExpectedSchema = target.ExpectedSchema,
                RestoredHostHash = target.RestoredHostHash
            }
        };
        return await store.TrySetAsync(checkpoint).ConfigureAwait(false) ? checkpoint : null;
    }

    internal static async Task<bool> MarkAwaitingDeployAsync(
        IWorkflowOperationStore store,
        WorkflowOperationRecord checkpoint,
        CancellationToken cancellationToken)
    {
        var current = await store.GetAsync(checkpoint.OperationId, cancellationToken).ConfigureAwait(false) ?? checkpoint;
        var ready = current with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Waiting for prior image and its protection window.",
            PreMigrationRestore = checkpoint.PreMigrationRestore! with { Phase = "awaiting-deploy" }
        };
        return await store.TrySetAsync(ready, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<bool> MirrorStateAsync(
        (IWorkflowOperationStore Store, IOperationProposalStore? Proposals, IRestoredControlPlaneMirror Mirror) deps,
        (string RestoreId, string DeployId) ids,
        CancellationToken cancellationToken)
    {
        var restore = await deps.Store.GetAsync(ids.RestoreId, cancellationToken).ConfigureAwait(false);
        if (restore is null)
        {
            return false;
        }

        var deployRecord = await deps.Store.GetAsync(ids.DeployId, cancellationToken).ConfigureAwait(false);
        var cellOwner = await deps.Store.GetAsync(RestoreDeployAdmission.CellOwnerId, cancellationToken).ConfigureAwait(false);
        OperationProposal? proposal = null;
        if (deps.Proposals is not null && !string.IsNullOrWhiteSpace(restore.Audit.ProposalId))
        {
            proposal = await deps.Proposals.GetAsync(restore.Audit.ProposalId, cancellationToken).ConfigureAwait(false);
        }

        return await deps.Mirror.CopyToRestoredAsync(new RestoredControlPlaneState
        {
            Restore = restore,
            Deploy = deployRecord,
            CellOwner = cellOwner,
            Proposal = proposal,
        }, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed record RestoredControlPlaneState
{
    public required WorkflowOperationRecord Restore { get; init; }
    public WorkflowOperationRecord? Deploy { get; init; }
    public WorkflowOperationRecord? CellOwner { get; init; }
    public OperationProposal? Proposal { get; init; }
}

internal sealed record RestoredMirrorConnection(
    IRestoredConnectionOpener Opener,
    IConnectionSecretRetarget Secrets,
    IOptions<RestoreCellOptions> Options);

internal sealed record RestoredMirrorTables(
    JobStoreDatabase Database,
    WorkflowOperationRetention Operations,
    IOptions<ControlPlaneRetentionOptions> Proposals);

// Copies the active restore, its child deploy, cell owner, and approval proposal into the
// restored database after the connection secret switches, so the operation can be looked up
// and completed once serving processes move to the restored database.
internal sealed class PostgresRestoredControlPlaneMirror(
    RestoredMirrorConnection target,
    RestoredMirrorTables tables) : IRestoredControlPlaneMirror
{
    private readonly string _operationsTable = tables.Database.Table("workflow_operations");
    private readonly string _proposalsTable = tables.Database.Table("operation_proposals");

    public async Task<bool> CopyToRestoredAsync(RestoredControlPlaneState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);

        var expectedHostHash = state.Restore.PreMigrationRestore?.RestoredHostHash;
        var host = await target.Secrets.ReadHostAsync(target.Options.Value.ConnectionSecretId, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(host) || !RestoredDatabaseHost.Matches(host, expectedHostHash))
        {
            return false;
        }

        await using var dbConnection = await target.Opener.OpenAsync(host, cancellationToken).ConfigureAwait(false);
        if (dbConnection is not NpgsqlConnection connection)
        {
            return false;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (state.Proposal is { } proposal)
        {
            await UpsertProposalAsync(transaction, proposal, cancellationToken).ConfigureAwait(false);
        }

        await UpsertWorkflowAsync(transaction, state.Restore, cancellationToken).ConfigureAwait(false);
        if (state.Deploy is { } deploy)
        {
            await UpsertWorkflowAsync(transaction, deploy, cancellationToken).ConfigureAwait(false);
        }

        if (state.CellOwner is { } owner)
        {
            await UpsertWorkflowAsync(transaction, owner, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task UpsertProposalAsync(
        NpgsqlTransaction transaction,
        OperationProposal proposal,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {_proposalsTable} (proposal_id, version, kind, active, updated_at, expires_at, record)
            VALUES (@proposal_id, @version, @kind, @active, @updated_at, now() + @retention, @record)
            ON CONFLICT (proposal_id) DO UPDATE SET
                version = EXCLUDED.version,
                kind = EXCLUDED.kind,
                active = EXCLUDED.active,
                updated_at = EXCLUDED.updated_at,
                expires_at = EXCLUDED.expires_at,
                record = EXCLUDED.record
            WHERE {_proposalsTable}.version <= EXCLUDED.version
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        var parameters = command.Parameters;
        parameters.Add(new NpgsqlParameter("proposal_id", NpgsqlDbType.Text) { Value = proposal.ProposalId });
        parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Bigint) { Value = proposal.Version });
        parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Text) { Value = proposal.Kind.ToString() });
        parameters.Add(new NpgsqlParameter("active", NpgsqlDbType.Boolean) { Value = PostgresOperationProposalStore.IsActive(proposal) });
        parameters.Add(new NpgsqlParameter("updated_at", NpgsqlDbType.TimestampTz) { Value = proposal.UpdatedAt.ToUniversalTime() });
        parameters.Add(new NpgsqlParameter("retention", NpgsqlDbType.Interval) { Value = tables.Proposals.Value.Proposals });
        parameters.Add(new NpgsqlParameter("record", NpgsqlDbType.Json)
        {
            Value = JsonSerializer.Serialize(proposal, OperationProposalJsonContext.Default.OperationProposal)
        });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task UpsertWorkflowAsync(
        NpgsqlTransaction transaction,
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {_operationsTable} (
                operation_id, version, kind, status, active, created_at, updated_at, completed_at,
                deploy_target_id, metadata_package_id, expires_at, record)
            VALUES (
                @operation_id, @version, @kind, @status, @active, @created_at, @updated_at, @completed_at,
                @deploy_target_id, @metadata_package_id, now() + @retention, @record)
            ON CONFLICT (operation_id) DO UPDATE SET
                version = EXCLUDED.version, kind = EXCLUDED.kind, status = EXCLUDED.status,
                active = EXCLUDED.active, created_at = EXCLUDED.created_at, updated_at = EXCLUDED.updated_at,
                completed_at = EXCLUDED.completed_at, deploy_target_id = EXCLUDED.deploy_target_id,
                metadata_package_id = EXCLUDED.metadata_package_id, expires_at = EXCLUDED.expires_at,
                record = EXCLUDED.record
            WHERE {_operationsTable}.version <= EXCLUDED.version
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        BindWorkflowParameters(command.Parameters, operation);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private void BindWorkflowParameters(NpgsqlParameterCollection parameters, WorkflowOperationRecord operation)
    {
        var packageId = operation.Kind == WorkflowOperationKind.MetadataRelease
            ? operation.MetadataRelease?.PackageId?.Trim()
            : null;
        var deployTargetId = operation.Kind == WorkflowOperationKind.Deploy
            ? operation.Deploy?.TargetId
            : null;
        var retention = string.Equals(operation.OperationId, RestoreDeployAdmission.CellOwnerId, StringComparison.Ordinal)
            ? RestoreDeployAdmission.OwnerRetention
            : tables.Operations.For(operation.Kind);
        parameters.Add(new NpgsqlParameter("operation_id", NpgsqlDbType.Text) { Value = operation.OperationId });
        parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Bigint) { Value = operation.Version });
        parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Text) { Value = operation.Kind.ToString() });
        parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = operation.Status.ToString() });
        parameters.Add(new NpgsqlParameter("active", NpgsqlDbType.Boolean) { Value = !PostgresWorkflowOperationStore.IsTerminal(operation.Status) });
        parameters.Add(new NpgsqlParameter("created_at", NpgsqlDbType.TimestampTz) { Value = operation.CreatedAt.ToUniversalTime() });
        parameters.Add(new NpgsqlParameter("updated_at", NpgsqlDbType.TimestampTz) { Value = operation.UpdatedAt.ToUniversalTime() });
        parameters.Add(new NpgsqlParameter("completed_at", NpgsqlDbType.TimestampTz)
        {
            Value = operation.CompletedAt.HasValue ? operation.CompletedAt.Value.ToUniversalTime() : DBNull.Value
        });
        parameters.Add(new NpgsqlParameter("deploy_target_id", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(deployTargetId) ? DBNull.Value : deployTargetId
        });
        parameters.Add(new NpgsqlParameter("metadata_package_id", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(packageId) ? DBNull.Value : packageId
        });
        parameters.Add(new NpgsqlParameter("retention", NpgsqlDbType.Interval) { Value = retention });
        parameters.Add(new NpgsqlParameter("record", NpgsqlDbType.Json)
        {
            Value = JsonSerializer.Serialize(operation, ControlPlaneJsonContext.Default.WorkflowOperationRecord)
        });
    }
}
