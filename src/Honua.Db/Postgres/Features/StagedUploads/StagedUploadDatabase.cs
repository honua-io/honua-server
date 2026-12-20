// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.StagedUploads;

// Table names and the session row mapping shared by the staged upload stores.
internal sealed class StagedUploadDatabase(IAdoNetDatabaseConnectionProvider connectionProvider, string schema)
{
    internal const string NoLock = "";

    public string Sessions { get; } = SchemaSearchPath.QualifyTable("staged_upload_sessions", schema);

    public string Parts { get; } = SchemaSearchPath.QualifyTable("staged_upload_parts", schema);

    public string Leases { get; } = SchemaSearchPath.QualifyTable("staged_artifact_leases", schema);

    public async Task<T> ReadAsync<T>(Func<StagedUploadQuery, Task<T>> query, CancellationToken cancellationToken)
    {
        await using var connectionOwner = await connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await query(new StagedUploadQuery(connectionOwner.RequireNpgsqlConnection(), null, cancellationToken)).ConfigureAwait(false);
    }

    public async Task<T> InTransactionAsync<T>(Func<StagedUploadQuery, Task<T>> work, CancellationToken cancellationToken)
    {
        await using var connectionOwner = await connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = connectionOwner.RequireNpgsqlConnection();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await work(new StagedUploadQuery(connection, transaction, cancellationToken)).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<StagedUploadSession> ReadSessionAsync(StagedUploadQuery query, StagedUploadSessionKey key, string locking)
    {
        await using var command = query.Command($"""
            SELECT session_id, owner_id, idempotency_key, file_name, media_type, size_bytes, content_sha256, part_size_bytes,
                CASE WHEN state IN ('uploading', 'completed') AND expires_at <= clock_timestamp() THEN 'expired' ELSE state END,
                created_at, expires_at, completed_at, content_key
            FROM {Sessions} WHERE session_id = @session AND owner_id = @owner {locking}
            """);
        command.Parameters.AddWithValue("session", key.SessionId);
        command.Parameters.AddWithValue("owner", key.OwnerId);
        await using var reader = await command.ExecuteReaderAsync(query.CancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(query.CancellationToken).ConfigureAwait(false)
            ? MapSession(reader)
            : throw new StagedUploadException(StagedUploadFailure.NotFound, "Upload session was not found.");
    }

    internal static StagedUploadState ParseState(string state) => state switch
    {
        "uploading" => StagedUploadState.Uploading,
        "completed" => StagedUploadState.Completed,
        "aborted" => StagedUploadState.Aborted,
        "expired" => StagedUploadState.Expired,
        _ => throw new StagedUploadException(StagedUploadFailure.InvalidState, "Unknown upload session state."),
    };

    private static StagedUploadSession MapSession(NpgsqlDataReader reader) => new()
    {
        SessionId = reader.GetGuid(0),
        Request = new StagedUploadRequest
        {
            OwnerId = reader.GetString(1),
            IdempotencyKey = reader.GetString(2),
            FileName = reader.GetString(3),
            MediaType = reader.GetString(4),
            SizeBytes = reader.GetInt64(5),
            Sha256 = reader.GetFieldValue<byte[]>(6),
        },
        PartSizeBytes = reader.GetInt32(7),
        State = ParseState(reader.GetString(8)),
        CreatedAt = new DateTimeOffset(reader.GetDateTime(9)),
        ExpiresAt = new DateTimeOffset(reader.GetDateTime(10)),
        CompletedAt = reader.IsDBNull(11) ? null : new DateTimeOffset(reader.GetDateTime(11)),
        ContentKey = reader.IsDBNull(12) ? null : reader.GetString(12),
    };
}

internal readonly record struct StagedUploadQuery(
    NpgsqlConnection Connection, NpgsqlTransaction? Transaction, CancellationToken CancellationToken)
{
    public NpgsqlCommand Command(string sql) => new(sql, Connection, Transaction);
}
