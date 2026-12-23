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
        => database.ReadAsync(async query =>
        {
            var fingerprint = Fingerprint(request);
            var sessionId = Guid.NewGuid();
            var candidate = new NewSession { SessionId = sessionId, Request = request, Terms = terms, Fingerprint = fingerprint };
            var created = await InsertSessionAsync(query, candidate).ConfigureAwait(false);
            if (!created)
            {
                sessionId = await FindReplayedSessionAsync(query, request, fingerprint).ConfigureAwait(false);
            }

            var key = new StagedUploadSessionKey(request.OwnerId, sessionId);
            var stored = await database.ReadSessionAsync(query, key, StagedUploadDatabase.NoLock).ConfigureAwait(false);
            var parts = created ? [] : await ReadPartsAsync(query, sessionId).ConfigureAwait(false);
            return new StagedUploadBeginning { Session = stored with { Parts = parts }, IsReplay = !created };
        }, cancellationToken);

    private async Task<bool> InsertSessionAsync(PostgresCommandContext query, NewSession session)
    {
        await using var command = query.Command($"""
            INSERT INTO {database.Sessions} (session_id, owner_id, idempotency_key, request_sha256, file_name,
                media_type, size_bytes, content_sha256, part_size_bytes, expires_at)
            VALUES (@session, @owner, @key, @fingerprint, @fileName, @mediaType, @size, @digest, @partSize, now() + @lifetime)
            ON CONFLICT (owner_id, idempotency_key) DO NOTHING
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
        return await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false) == 1;
    }

    private async Task<Guid> FindReplayedSessionAsync(PostgresCommandContext query, StagedUploadRequest request, byte[] fingerprint)
    {
        await using var command = query.Command(
            $"SELECT session_id, request_sha256 FROM {database.Sessions} WHERE owner_id = @owner AND idempotency_key = @key");
        command.Parameters.AddWithValue("owner", request.OwnerId);
        command.Parameters.AddWithValue("key", request.IdempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(query.CancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(query.CancellationToken).ConfigureAwait(false))
        {
            throw new StagedUploadException(StagedUploadFailure.NotFound, "Upload session was not found.");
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
