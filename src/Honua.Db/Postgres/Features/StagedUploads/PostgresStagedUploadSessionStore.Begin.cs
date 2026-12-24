// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.StagedUploads;

internal sealed partial class PostgresStagedUploadSessionStore
{
    private const int FingerprintVersion = 1;

    public Task<StagedUploadBeginning> BeginAsync(
        StagedUploadRequest request, StagedUploadTerms terms, CancellationToken cancellationToken = default)
        => database.InTransactionAsync(async query =>
        {
            var fingerprint = Fingerprint(request);
            await LockAdmissionAsync(query).ConfigureAwait(false);
            if (await FindReplayedSessionAsync(query, request, fingerprint).ConfigureAwait(false) is { } existing)
            {
                var replayed = await ReadWithPartsAsync(query, new StagedUploadSessionKey(request.OwnerId, existing)).ConfigureAwait(false);
                return new StagedUploadBeginning { Session = replayed, IsReplay = true };
            }

            await EnsureCapacityAsync(query, request.SizeBytes, terms.Limits).ConfigureAwait(false);
            var sessionId = Guid.NewGuid();
            var candidate = new NewSession { SessionId = sessionId, Request = request, Terms = terms, Fingerprint = fingerprint };
            await InsertSessionAsync(query, candidate).ConfigureAwait(false);
            var created = await ReadWithPartsAsync(query, new StagedUploadSessionKey(request.OwnerId, sessionId)).ConfigureAwait(false);
            return new StagedUploadBeginning { Session = created, IsReplay = false };
        }, cancellationToken);

    // Statements after this lock see every session admitted by another server, so two requests cannot both take the last slot.
    private async Task LockAdmissionAsync(PostgresCommandContext query)
    {
        await using var command = query.Command("SELECT pg_advisory_xact_lock(hashtextextended(@scope, 0))");
        command.Parameters.AddWithValue("scope", $"staged-upload-admission:{database.Sessions}");
        await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
    }

    // A closed session counts until its files are removed, so aborting and starting again cannot exceed the limit.
    private async Task EnsureCapacityAsync(PostgresCommandContext query, long sizeBytes, StagedUploadLimits limits)
    {
        await using var command = query.Command($"""
            SELECT count(*) FILTER (WHERE state = 'uploading' AND expires_at > clock_timestamp()),
                COALESCE(sum(size_bytes), 0)::bigint
            FROM {database.Sessions} WHERE state IN ('uploading', 'completed') OR cleanup_pending
            """);
        await using var reader = await command.ExecuteReaderAsync(query.CancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(query.CancellationToken).ConfigureAwait(false);
        if (reader.GetInt64(0) >= limits.MaxOpenSessions)
        {
            throw StagedUploadException.SessionLimitReached();
        }

        if (sizeBytes > limits.MaxStagedBytes - reader.GetInt64(1))
        {
            throw StagedUploadException.StagedBytesLimitReached();
        }
    }

    private async Task InsertSessionAsync(PostgresCommandContext query, NewSession session)
    {
        await using var command = query.Command($"""
            INSERT INTO {database.Sessions} (session_id, owner_id, idempotency_key, request_sha256, file_name,
                media_type, size_bytes, content_sha256, part_size_bytes, expires_at)
            VALUES (@session, @owner, @key, @fingerprint, @fileName, @mediaType, @size, @digest, @partSize, now() + @lifetime)
            """);
        var request = session.Request;
        command.Parameters.AddWithValue("session", session.SessionId);
        command.Parameters.AddWithValue("owner", request.OwnerId);
        command.Parameters.AddWithValue("key", request.IdempotencyKey);
        command.Parameters.AddWithValue("fingerprint", session.Fingerprint);
        command.Parameters.AddWithValue("fileName", request.FileName);
        command.Parameters.AddWithValue("mediaType", request.MediaType);
        command.Parameters.AddWithValue("size", request.SizeBytes);
        command.Parameters.AddWithValue("digest", request.Sha256);
        command.Parameters.AddWithValue("partSize", session.Terms.PartSizeBytes);
        command.Parameters.AddWithValue("lifetime", session.Terms.Lifetime);
        await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
    }

    private async Task<Guid?> FindReplayedSessionAsync(PostgresCommandContext query, StagedUploadRequest request, byte[] fingerprint)
    {
        await using var command = query.Command(
            $"SELECT session_id, request_sha256 FROM {database.Sessions} WHERE owner_id = @owner AND idempotency_key = @key");
        command.Parameters.AddWithValue("owner", request.OwnerId);
        command.Parameters.AddWithValue("key", request.IdempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(query.CancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(query.CancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return CryptographicOperations.FixedTimeEquals(reader.GetFieldValue<byte[]>(1), fingerprint)
            ? reader.GetGuid(0)
            : throw new StagedUploadException(
                StagedUploadFailure.IdempotencyConflict, "The idempotency key belongs to a different upload request.");
    }

    // Part size and expiry are server policy, so changing them does not make a retry a different request.
    private static byte[] Fingerprint(StagedUploadRequest request)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(FingerprintVersion);
            writer.Write(request.OwnerId);
            writer.Write(request.IdempotencyKey);
            writer.Write(request.FileName);
            writer.Write(request.MediaType);
            writer.Write(request.SizeBytes);
            writer.Write(request.Sha256);
        }

        return SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }

    private sealed record NewSession
    {
        public required Guid SessionId { get; init; }

        public required StagedUploadRequest Request { get; init; }

        public required StagedUploadTerms Terms { get; init; }

        public required byte[] Fingerprint { get; init; }
    }
}
