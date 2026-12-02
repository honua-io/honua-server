// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Assets;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Assets;

internal readonly record struct RequestPhotoClaimBatch(WorkTask Task, string Owner, Guid[] PhotoIds);

internal static class PostgresWorkTaskRequestPhotoClaims
{
    public const string Columns = """
        photo_id, task_id, owner_subject, service_id, profile_id, asset_id,
        filename, content_type, size_bytes, sha256, blob_key, status,
        expires_at, created_at, claimed_at
        """;

    private const string ClaimSql = """
        WITH requested (photo_id, claim_order) AS (
            SELECT photo_id, (ordinality - 1)::integer
            FROM unnest(@ids) WITH ORDINALITY AS u(photo_id, ordinality)
        ),
        locked AS MATERIALIZED (
            SELECT p.photo_id, r.claim_order
            FROM honua.work_task_request_photos AS p
            INNER JOIN requested AS r ON r.photo_id = p.photo_id
            ORDER BY p.photo_id
            FOR UPDATE
        )
        UPDATE honua.work_task_request_photos AS p
        SET status = 'claimed',
            claimed_task_id = @task_id,
            claimed_at = clock_timestamp(),
            claim_order = locked.claim_order
        FROM locked
        WHERE p.photo_id = locked.photo_id
          AND p.task_id = @task_id
          AND p.owner_subject = @owner
          AND p.service_id = @service_id
          AND p.profile_id = @profile_id
          AND p.asset_id = @asset_id
          AND p.status = 'ready'
          AND p.expires_at > clock_timestamp()
        RETURNING p.photo_id, p.task_id, p.owner_subject, p.service_id, p.profile_id, p.asset_id,
            p.filename, p.content_type, p.size_bytes, p.sha256, p.blob_key, p.status,
            p.expires_at, p.created_at, p.claimed_at, p.claim_order
        """;

    public static async Task<(WorkTaskRequestPhoto[]? Claimed, AssetCommandResult? Error)> ClaimAsync(
        NpgsqlTransaction transaction,
        RequestPhotoClaimBatch claim,
        CancellationToken cancellationToken)
    {
        var ids = claim.PhotoIds;
        if (ids.Length == 0)
        {
            return ([], null);
        }

        if (claim.Task.ProfileId is not Guid profileId || string.IsNullOrEmpty(claim.Task.AssetId) ||
            ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
        {
            return (null, Invalid());
        }

        await using var command = new NpgsqlCommand(ClaimSql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        command.Parameters.AddWithValue("task_id", NpgsqlDbType.Uuid, claim.Task.TaskId);
        command.Parameters.AddWithValue("owner", NpgsqlDbType.Text, claim.Owner);
        command.Parameters.AddWithValue("service_id", NpgsqlDbType.Text, claim.Task.ServiceId);
        command.Parameters.AddWithValue("profile_id", NpgsqlDbType.Uuid, profileId);
        command.Parameters.AddWithValue("asset_id", NpgsqlDbType.Text, claim.Task.AssetId);

        var claimed = await ReadClaimedAsync(command, ids.Length, cancellationToken).ConfigureAwait(false);
        return claimed is null ? (null, Invalid()) : (claimed, null);
    }

    private static async Task<WorkTaskRequestPhoto[]?> ReadClaimedAsync(
        NpgsqlCommand command,
        int expectedCount,
        CancellationToken cancellationToken)
    {
        var claimed = new List<(int Order, WorkTaskRequestPhoto Photo)>(expectedCount);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            claimed.Add((reader.GetInt32(15), ReadRow(reader)));
        }

        if (claimed.Count != expectedCount)
        {
            return null;
        }

        claimed.Sort(static (left, right) => left.Order.CompareTo(right.Order));
        return [.. claimed.Select(static entry => entry.Photo)];
    }

    public static async Task<WorkTaskRequestPhoto[]> LoadClaimedAsync(
        (NpgsqlConnection Connection, NpgsqlTransaction? Transaction) session,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns}
            FROM honua.work_task_request_photos
            WHERE claimed_task_id = @task_id AND status = 'claimed'
            ORDER BY claim_order, photo_id
            """,
            session.Connection,
            session.Transaction);
        command.Parameters.AddWithValue("task_id", NpgsqlDbType.Uuid, taskId);
        return await ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Dictionary<Guid, WorkTaskRequestPhoto[]>> LoadClaimedBatchAsync(
        NpgsqlConnection connection,
        Guid[] taskIds,
        CancellationToken cancellationToken)
    {
        if (taskIds.Length == 0)
        {
            return [];
        }

        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns}
            FROM honua.work_task_request_photos
            WHERE claimed_task_id = ANY(@task_ids) AND status = 'claimed'
            ORDER BY claimed_task_id, claim_order, photo_id
            """,
            connection);
        command.Parameters.AddWithValue("task_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, taskIds);
        var photos = await ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
        return photos
            .GroupBy(static photo => photo.TaskId)
            .ToDictionary(static group => group.Key, static group => group.ToArray());
    }

    public static async Task<WorkTaskRequestPhoto[]> ReadRowsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var results = new List<WorkTaskRequestPhoto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadRow(reader));
        }

        return [.. results];
    }

    public static WorkTaskRequestPhoto ReadRow(DbDataReader reader) => new()
    {
        PhotoId = reader.GetGuid(0),
        TaskId = reader.GetGuid(1),
        OwnerSubject = reader.GetString(2),
        ServiceId = reader.GetString(3),
        ProfileId = reader.GetGuid(4),
        AssetId = reader.GetString(5),
        Filename = reader.GetString(6),
        ContentType = reader.GetString(7),
        SizeBytes = reader.GetInt64(8),
        Sha256 = reader.GetString(9),
        BlobKey = reader.GetString(10),
        Status = reader.GetString(11),
        ExpiresAt = PostgresAssetReading.RequiredTime(reader, 12),
        CreatedAt = PostgresAssetReading.RequiredTime(reader, 13),
        ClaimedAt = PostgresAssetReading.OptionalTime(reader, 14),
    };

    private static AssetCommandResult Invalid()
        => new(AssetCommandStatus.Rejected, null,
            "Request photos must be ready, unexpired uploads staged by the same actor for this task and asset.")
        { Field = "requestPhotoIds" };
}
