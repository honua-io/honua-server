// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Assets;

internal sealed class PostgresWorkTaskStore : IWorkTaskStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _generationTable;
    private readonly PostgresWorkTaskCommit _commit = new();

    public PostgresWorkTaskStore(IAdoNetDatabaseConnectionProvider connectionProvider, string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _generationTable = SchemaSearchPath.QualifyTable("configuration_generation", schemaName);
    }

    public async Task<WorkTaskListResult> ListAsync(WorkTaskQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            _commit.Rows.SelectWithProfileSql(
                """
                t.service_id = @service_id AND t.object_id > @after
                    AND (@allowed_layer_ids::integer[] IS NULL OR (@include_assetless AND t.profile_id IS NULL) OR p.layer_id = ANY(@allowed_layer_ids))
                    AND (@status::text IS NULL OR t.status = @status)
                    AND (@assignee::text IS NULL OR t.assignee = @assignee)
                    AND (@task_type::text IS NULL OR t.task_type = @task_type)
                ORDER BY t.object_id LIMIT @limit
                """),
            connection);
        AddListParameters(command, query);

        var items = new List<WorkTask>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(PostgresWorkTaskRows.Read(reader));
            }
        }

        var hasMore = PostgresAssetReading.TrimToPage(items, query.Limit);
        await AttachRequestPhotosAsync(connection, items, cancellationToken).ConfigureAwait(false);

        return new WorkTaskListResult
        {
            Items = items,
            NextCursor = hasMore ? items[^1].ObjectId.ToString(CultureInfo.InvariantCulture) : null,
        };
    }

    public async Task<WorkTask?> GetAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var task = await _commit.Rows.GetAsync(connection, taskId, cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            return null;
        }

        var photos = await PostgresWorkTaskRequestPhotoClaims.LoadClaimedAsync((connection, null), taskId, cancellationToken).ConfigureAwait(false);
        return photos.Length > 0 ? task with { RequestPhotos = photos } : task;
    }

    public async Task<AssetCommandResult?> FindReceiptAsync(AssetCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await _commit.Receipts.FindAsync(connection, command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AssetCommandResult> CreateAsync(WorkTaskDraft draft, AssetCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(command);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        if (await _commit.Receipts.LockAndFindAsync(transaction, command, cancellationToken).ConfigureAwait(false) is { } replay)
        {
            return replay;
        }

        if (draft.ConfigurationGeneration is long expectedGeneration &&
            !await LockGenerationAsync(transaction, expectedGeneration, cancellationToken).ConfigureAwait(false))
        {
            return new AssetCommandResult(AssetCommandStatus.Rejected, null,
                "Configuration changed or is unavailable; reload and retry.")
            { Field = "configurationGeneration" };
        }

        return await CreateLockedAsync(transaction, (draft, command), cancellationToken).ConfigureAwait(false);
    }

    private async Task<AssetCommandResult> CreateLockedAsync(
        NpgsqlTransaction transaction,
        (WorkTaskDraft Draft, AssetCommand Command) creation,
        CancellationToken cancellationToken)
    {
        var (draft, command) = creation;
        if (!await _commit.Rows.InsertAsync(transaction, draft, cancellationToken).ConfigureAwait(false))
        {
            return new AssetCommandResult(AssetCommandStatus.VersionConflict, null, "A task with this ID already exists.");
        }

        var task = (await _commit.Rows.LockAsync(transaction, draft.Task.TaskId, cancellationToken).ConfigureAwait(false))!;
        var (claimed, claimError) = await PostgresWorkTaskRequestPhotoClaims.ClaimAsync(
            transaction,
            new RequestPhotoClaimBatch(task, command.Actor, draft.RequestPhotoIds),
            cancellationToken).ConfigureAwait(false);
        if (claimError is not null)
        {
            return claimError;
        }

        if (claimed is { Length: > 0 })
        {
            task = task with { RequestPhotos = claimed };
        }

        var history = PostgresWorkTaskCommit.HistoryEvent(command, (null, task), CreatedFields(task));
        return await _commit.AcceptAsync(transaction, (command, history, PostgresWorkTaskCommit.Accepted(command, task)), cancellationToken).ConfigureAwait(false);
    }

    public async Task<AssetCommandResult> TransitionAsync(WorkTaskTransitionCommand transition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transition);

        var command = transition.Command;
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        if (await _commit.Receipts.LockAndFindAsync(transaction, command, cancellationToken).ConfigureAwait(false) is { } replay)
        {
            return replay;
        }

        var current = await _commit.Rows.LockAsync(transaction, transition.TaskId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return AssetCommandResult.NotFound;
        }

        // Permission is settled before the current version is disclosed in a conflict.
        if (WorkTaskStateMachine.CheckPrecondition(current, transition.Request.Action ?? string.Empty, transition.Actor) is { Forbidden: true } forbidden)
        {
            return new AssetCommandResult(AssetCommandStatus.Forbidden, null, forbidden.Reason);
        }

        if (current.Version != transition.Request.ExpectedVersion)
        {
            return AssetCommandResult.VersionConflict(command.CommandId, current.Version, "task");
        }

        var decision = WorkTaskStateMachine.Decide(current, transition.Request, transition.Actor);
        if (!decision.Allowed)
        {
            return new AssetCommandResult(decision.Forbidden ? AssetCommandStatus.Forbidden : AssetCommandStatus.Rejected, null, decision.Reason);
        }

        return await ApplyTransitionAsync(transaction, (transition, current, decision), cancellationToken).ConfigureAwait(false);
    }

    private async Task<AssetCommandResult> ApplyTransitionAsync(
        NpgsqlTransaction transaction,
        (WorkTaskTransitionCommand Transition, WorkTask Current, WorkTaskDecision Decision) state,
        CancellationToken cancellationToken)
    {
        var (transition, current, decision) = state;
        var command = transition.Command;
        var updated = await _commit.Rows.ApplyTransitionAsync(
            transaction,
            new WorkTaskTransitionRow { TaskId = current.TaskId, ExpectedVersion = current.Version, Status = decision.NewStatus!, Assignee = decision.NewAssignee, Reason = transition.Request.Reason },
            cancellationToken).ConfigureAwait(false);
        var photos = await PostgresWorkTaskRequestPhotoClaims
            .LoadClaimedAsync((transaction.Connection!, transaction), updated.TaskId, cancellationToken)
            .ConfigureAwait(false);
        if (photos.Length > 0)
        {
            updated = updated with { RequestPhotos = photos };
        }

        var history = PostgresWorkTaskCommit.HistoryEvent(command, (current, updated), ChangedFields(current, updated)) with
        {
            ObservedAt = transition.Request.ObservedAt,
            Reason = transition.Request.Reason,
        };
        return await _commit.AcceptAsync(transaction, (command, history, PostgresWorkTaskCommit.Accepted(command, updated)), cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkTaskHistoryResult> ListHistoryAsync(WorkTaskHistoryQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await _commit.Rows.ListHistoryAsync(connection, query, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AttachRequestPhotosAsync(
        NpgsqlConnection connection,
        List<WorkTask> items,
        CancellationToken cancellationToken)
    {
        var photosByTask = await PostgresWorkTaskRequestPhotoClaims
            .LoadClaimedBatchAsync(connection, [.. items.Select(static item => item.TaskId)], cancellationToken)
            .ConfigureAwait(false);
        for (var index = 0; index < items.Count; index++)
        {
            if (photosByTask.TryGetValue(items[index].TaskId, out var photos))
            {
                items[index] = items[index] with { RequestPhotos = photos };
            }
        }
    }

    private async Task<bool> LockGenerationAsync(NpgsqlTransaction transaction, long expected, CancellationToken cancellationToken)
    {
        await using var fence = new NpgsqlCommand(
            $"SELECT generation FROM {_generationTable} WHERE singleton FOR SHARE",
            transaction.Connection,
            transaction);
        return await fence.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long current && current == expected;
    }

    private static string[] CreatedFields(WorkTask task)
    {
        var fields = new List<string>(6) { "status", "assignee", "geometry", "form" };
        if (task.Notes is not null)
        {
            fields.Add("notes");
        }

        if (task.RequestPhotos is { Count: > 0 })
        {
            fields.Add("requestPhotos");
        }

        return [.. fields];
    }

    private static string[] ChangedFields(WorkTask before, WorkTask after)
    {
        var changed = new List<string>();
        if (!string.Equals(before.Status, after.Status, StringComparison.Ordinal))
        {
            changed.Add("status");
        }

        if (!string.Equals(before.Assignee, after.Assignee, StringComparison.Ordinal))
        {
            changed.Add("assignee");
        }

        if (!string.Equals(before.CancelReason, after.CancelReason, StringComparison.Ordinal))
        {
            changed.Add("cancelReason");
        }

        return [.. changed];
    }

    private static void AddListParameters(NpgsqlCommand command, WorkTaskQuery query)
    {
        command.Parameters.AddWithValue("service_id", NpgsqlDbType.Text, query.ServiceId);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Bigint, query.AfterObjectId);
        command.Parameters.AddWithValue("allowed_layer_ids", NpgsqlDbType.Array | NpgsqlDbType.Integer, query.AllowedLayerIds?.ToArray() ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("include_assetless", NpgsqlDbType.Boolean, query.IncludeAssetless);
        command.Parameters.AddWithValue("status", NpgsqlDbType.Text, (object?)query.Status ?? DBNull.Value);
        command.Parameters.AddWithValue("assignee", NpgsqlDbType.Text, (object?)query.Assignee ?? DBNull.Value);
        command.Parameters.AddWithValue("task_type", NpgsqlDbType.Text, (object?)query.Type ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, query.Limit + 1);
    }
}
