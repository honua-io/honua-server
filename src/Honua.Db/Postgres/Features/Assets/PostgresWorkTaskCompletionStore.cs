// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Assets;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.FeatureStore;
using Npgsql;

namespace Honua.Db.Postgres.Features.Assets;

internal sealed class PostgresWorkTaskCompletionStore : IWorkTaskCompletionStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly PostgresWorkTaskWriteback _writeback;
    private readonly string _generationTable;
    private readonly PostgresWorkTaskCommit _commit = new();
    private readonly PostgresWorkTaskRecords _records = new();
    private readonly PostgresWorkTaskCompletionConflicts _conflicts = new();

    public PostgresWorkTaskCompletionStore(IAdoNetDatabaseConnectionProvider connectionProvider, PostgresFeatureStoreRefactored features, string? schemaName = null)
    {
        _writeback = new PostgresWorkTaskWriteback(features);
        _generationTable = SchemaSearchPath.QualifyTable("configuration_generation", schemaName);
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
    }

    public async Task<AssetCommandResult> CompleteAsync(WorkTaskCompletionCommand completion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completion);

        var command = completion.Command;
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        if (await _commit.Receipts.LockAndFindAsync(transaction, command, cancellationToken).ConfigureAwait(false) is { } replay)
        {
            return replay;
        }

        if (!await LockGenerationAsync(transaction, completion.ConfigurationGeneration, cancellationToken).ConfigureAwait(false))
        {
            return new AssetCommandResult(AssetCommandStatus.Rejected, null,
                "Configuration changed or is unavailable; reload and retry.")
            { Field = "configurationGeneration" };
        }

        return await CompleteLockedAsync(transaction, completion, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> LockGenerationAsync(NpgsqlTransaction transaction, long expected, CancellationToken cancellationToken)
    {
        // Configuration writers lock this singleton before changing permissions or mappings.
        // Hold it before task/profile locks through the entire completion commit.
        await using var fence = new NpgsqlCommand(
            $"SELECT generation FROM {_generationTable} WHERE singleton FOR SHARE", transaction.Connection, transaction);
        var current = await fence.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return current is long value && value == expected;
    }

    private async Task<AssetCommandResult> CompleteLockedAsync(
        NpgsqlTransaction transaction, WorkTaskCompletionCommand completion, CancellationToken cancellationToken)
    {
        var command = completion.Command;
        var current = await _commit.Rows.LockAsync(transaction, completion.TaskId, cancellationToken).ConfigureAwait(false);
        if (current is null || current.ProfileId != completion.AuthorizedProfileId)
        {
            return AssetCommandResult.NotFound;
        }

        // Permission is settled before the current version is disclosed in a conflict.
        var decision = WorkTaskStateMachine.CheckPrecondition(current, WorkTaskAction.Complete, completion.Actor);
        if (decision is { Forbidden: true })
        {
            return new AssetCommandResult(AssetCommandStatus.Forbidden, null, decision.Reason);
        }

        if (current.Status == WorkTaskStatus.Completed && completion.Request.Form == current.Form)
        {
            if (await PostgresWorkTaskAttachmentClaims.ClaimAsync(transaction, (completion, command.CommandId), cancellationToken).ConfigureAwait(false) is { } invalid)
            {
                return invalid;
            }
            return await _conflicts.RetainAsync(transaction, (current, completion), cancellationToken).ConfigureAwait(false);
        }

        if (current.Version != completion.Request.ExpectedVersion)
        {
            return AssetCommandResult.VersionConflict(command.CommandId, current.Version, "task");
        }

        if (Refuse(current, completion, decision) is { } refused)
        {
            return refused;
        }

        return await PersistCompletionAsync(transaction, (current, completion), cancellationToken).ConfigureAwait(false);
    }

    private async Task<AssetCommandResult> PersistCompletionAsync(
        NpgsqlTransaction transaction,
        (WorkTask Current, WorkTaskCompletionCommand Completion) change,
        CancellationToken cancellationToken)
    {
        var (current, completion) = change;
        if (await PostgresWorkTaskWriteback.LockProfileAsync(transaction, change, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var command = completion.Command;
        var recordId = Guid.NewGuid();
        if (await PostgresWorkTaskAttachmentClaims.ClaimAsync(transaction, (completion, recordId), cancellationToken).ConfigureAwait(false) is { } invalid)
        {
            return invalid;
        }
        var completionRecord = new WorkTaskCompletionRecord { RecordId = recordId, Task = current, Request = completion.Request, Actor = command.Actor };
        await _records.InsertRecordAsync(transaction, completionRecord, cancellationToken).ConfigureAwait(false);
        var advanced = await _records.AdvanceSummaryAsync(transaction, completionRecord, cancellationToken).ConfigureAwait(false);
        FeatureEditResult? writebackResult = null;
        if (advanced)
        {
            var (failed, written) = await _writeback.ApplyAsync(transaction, completion.AssetWriteback, cancellationToken).ConfigureAwait(false);
            if (failed is not null)
            {
                return failed;
            }
            writebackResult = written;
        }
        var completed = await CompleteTaskWithPhotosAsync(transaction, completionRecord, cancellationToken).ConfigureAwait(false);
        return await AcceptCompletionAsync(transaction, (current, completed, completion, recordId, writebackResult), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<WorkTask> CompleteTaskWithPhotosAsync(
        NpgsqlTransaction transaction,
        WorkTaskCompletionRecord completionRecord,
        CancellationToken cancellationToken)
    {
        var completed = await _records.CompleteTaskAsync(transaction, completionRecord, cancellationToken).ConfigureAwait(false);
        var photos = await PostgresWorkTaskRequestPhotoClaims
            .LoadClaimedAsync((transaction.Connection!, transaction), completed.TaskId, cancellationToken)
            .ConfigureAwait(false);
        return photos.Length > 0 ? completed with { RequestPhotos = photos } : completed;
    }

    private async Task<AssetCommandResult> AcceptCompletionAsync(
        NpgsqlTransaction transaction,
        (WorkTask Current, WorkTask Completed, WorkTaskCompletionCommand Completion, Guid RecordId, FeatureEditResult? Writeback) commit,
        CancellationToken cancellationToken)
    {
        var (current, completed, completion, recordId, writebackResult) = commit;
        var command = completion.Command;
        var history = PostgresWorkTaskCommit.HistoryEvent(command, (current, completed), ["status", "completion"]) with
        {
            ObservedAt = completion.Request.ObservedAt,
        };
        var inspection = current.Type == WorkTaskType.Inspection;
        var response = PostgresWorkTaskCommit.Accepted(command, completed) with
        {
            InspectionId = inspection ? recordId : null,
            ServiceRecordId = inspection ? null : recordId,
        };
        var accepted = await _commit.AcceptAsync(transaction, (command, history, response), cancellationToken).ConfigureAwait(false);
        return writebackResult is null ? accepted : accepted with { AssetWritebackResult = writebackResult };
    }

    // Checked under the row lock, so the decision and the write see the same task.
    private static AssetCommandResult? Refuse(WorkTask current, WorkTaskCompletionCommand completion, WorkTaskDecision? decision)
    {
        if (decision is not null)
        {
            return new AssetCommandResult(AssetCommandStatus.Rejected, null, decision.Reason);
        }

        return completion.Request.Form == current.Form
            ? null
            : new AssetCommandResult(
                AssetCommandStatus.Rejected,
                null,
                $"The task is pinned to form {current.Form.FormId} version {current.Form.Version}.")
            { Field = "form" };
    }
}
