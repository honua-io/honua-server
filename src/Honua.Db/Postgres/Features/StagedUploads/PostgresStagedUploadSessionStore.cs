// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.StagedUploads;

internal sealed partial class PostgresStagedUploadSessionStore(StagedUploadDatabase database) : IStagedUploadSessionStore
{
    public Task<StagedUploadSession> GetAsync(StagedUploadSessionKey key, CancellationToken cancellationToken = default)
        => database.ReadAsync(query => ReadWithPartsAsync(query, key), cancellationToken);

    public Task<StagedUploadPart> AcknowledgePartAsync(
        StagedUploadSessionKey key, StagedUploadPart part, CancellationToken cancellationToken = default)
        => database.InTransactionAsync(async query =>
        {
            // The shared lock lets parts arrive in parallel while excluding completion, abort and expiry.
            var session = await database.ReadSessionAsync(query, key, "FOR SHARE").ConfigureAwait(false);
            session.EnsureUploading();
            await InsertPartAsync(query, key.SessionId, part).ConfigureAwait(false);
            var acknowledged = await ReadPartAsync(query, key.SessionId, part.Number).ConfigureAwait(false);
            return acknowledged.Sha256.AsSpan().SequenceEqual(part.Sha256)
                ? acknowledged
                : throw new StagedUploadException(StagedUploadFailure.PartConflict, "This part was already uploaded with different content.");
        }, cancellationToken);

    // Callers check expiry when completion starts. A long join that passes the deadline still commits,
    // unless the sweep has already closed the session and begun removing its parts.
    public Task<StagedUploadSession> CompleteAsync(
        StagedUploadSessionKey key, StagedUploadCompletion completion, CancellationToken cancellationToken = default)
        => database.InTransactionAsync(async query =>
        {
            var session = await database.ReadSessionAsync(query, key, "FOR UPDATE").ConfigureAwait(false);
            if (session.State == StagedUploadState.Completed)
            {
                return session;
            }

            if (await MarkCompletedAsync(query, key.SessionId, completion).ConfigureAwait(false) == 0)
            {
                session.EnsureUploading();
                throw new StagedUploadException(StagedUploadFailure.InvalidState, "Upload session is no longer accepting content.");
            }

            return await database.ReadSessionAsync(query, key, StagedUploadDatabase.NoLock).ConfigureAwait(false);
        }, cancellationToken);

    public Task AbortAsync(StagedUploadSessionKey key, TimeSpan tombstoneRetention, CancellationToken cancellationToken = default)
        => database.InTransactionAsync(async query =>
        {
            var session = await database.ReadSessionAsync(query, key, "FOR UPDATE").ConfigureAwait(false);
            if (session.CompletedAt is not null)
            {
                throw new StagedUploadException(StagedUploadFailure.InvalidState, "A completed upload cannot be aborted.");
            }

            await using var command = query.Command($"""
                UPDATE {database.Sessions}
                SET state = 'aborted', cleanup_pending = TRUE, purge_after = clock_timestamp() + @tombstone
                WHERE session_id = @session AND state = 'uploading'
                """);
            command.Parameters.AddWithValue("session", key.SessionId);
            command.Parameters.AddWithValue("tombstone", tombstoneRetention);
            return await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    private async Task<StagedUploadSession> ReadWithPartsAsync(PostgresCommandContext query, StagedUploadSessionKey key)
    {
        var session = await database.ReadSessionAsync(query, key, StagedUploadDatabase.NoLock).ConfigureAwait(false);
        return session with { Parts = await ReadPartsAsync(query, key.SessionId).ConfigureAwait(false) };
    }

    private async Task<int> MarkCompletedAsync(PostgresCommandContext query, Guid sessionId, StagedUploadCompletion completion)
    {
        await using var command = query.Command($"""
            UPDATE {database.Sessions}
            SET state = 'completed', content_key = @contentKey, completed_at = clock_timestamp(),
                expires_at = clock_timestamp() + @retention, cleanup_pending = TRUE
            WHERE session_id = @session AND state = 'uploading'
            """);
        command.Parameters.AddWithValue("session", sessionId);
        command.Parameters.AddWithValue("contentKey", completion.ContentKey);
        command.Parameters.AddWithValue("retention", completion.ArtifactRetention);
        return await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
    }

    private async Task InsertPartAsync(PostgresCommandContext query, Guid sessionId, StagedUploadPart part)
    {
        await using var command = query.Command($"""
            INSERT INTO {database.Parts} (session_id, part_number, size_bytes, content_sha256, storage_key)
            VALUES (@session, @number, @size, @digest, @storageKey)
            ON CONFLICT (session_id, part_number) DO NOTHING
            """);
        command.Parameters.AddWithValue("session", sessionId);
        command.Parameters.AddWithValue("number", part.Number);
        command.Parameters.AddWithValue("size", part.SizeBytes);
        command.Parameters.AddWithValue("digest", part.Sha256);
        command.Parameters.AddWithValue("storageKey", part.StorageKey);
        await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
    }

    private async Task<StagedUploadPart> ReadPartAsync(PostgresCommandContext query, Guid sessionId, int number)
    {
        await using var command = query.Command($"{SelectParts()} AND part_number = @number");
        command.Parameters.AddWithValue("session", sessionId);
        command.Parameters.AddWithValue("number", number);
        await using var reader = await command.ExecuteReaderAsync(query.CancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(query.CancellationToken).ConfigureAwait(false)
            ? MapPart(reader)
            : throw new StagedUploadException(StagedUploadFailure.InvalidState, "The uploaded part was not recorded.");
    }

    private async Task<IReadOnlyList<StagedUploadPart>> ReadPartsAsync(PostgresCommandContext query, Guid sessionId)
    {
        await using var command = query.Command($"{SelectParts()} ORDER BY part_number");
        command.Parameters.AddWithValue("session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(query.CancellationToken).ConfigureAwait(false);
        var parts = new List<StagedUploadPart>();
        while (await reader.ReadAsync(query.CancellationToken).ConfigureAwait(false))
        {
            parts.Add(MapPart(reader));
        }

        return parts;
    }

    private string SelectParts()
        => $"SELECT part_number, size_bytes, content_sha256, storage_key FROM {database.Parts} WHERE session_id = @session";

    private static StagedUploadPart MapPart(NpgsqlDataReader reader)
        => new()
        {
            Number = reader.GetInt32(0),
            SizeBytes = reader.GetInt64(1),
            Sha256 = reader.GetFieldValue<byte[]>(2),
            StorageKey = reader.GetString(3),
        };
}
