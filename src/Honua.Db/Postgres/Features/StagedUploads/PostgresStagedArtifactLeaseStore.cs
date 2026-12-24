// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.StagedUploads;

internal sealed class PostgresStagedArtifactLeaseStore(StagedUploadDatabase database) : IStagedArtifactLeaseStore
{
    // Claim and renew lock the session row, so neither can interleave with the sweep that expires it.
    private const string SessionLock = "FOR UPDATE";

    public Task<StagedUploadSession> ClaimAsync(StagedArtifactHold hold, TimeSpan duration, CancellationToken cancellationToken = default)
        => database.InTransactionAsync(async query =>
        {
            var session = await database.ReadSessionAsync(query, hold.Session, SessionLock).ConfigureAwait(false);
            // An artifact cannot be swept while it is leased, so a resumed holder keeps it past expiry.
            if (!await HoldsLiveLeaseAsync(query, hold).ConfigureAwait(false))
            {
                EnsureArtifactAvailable(session.State);
            }

            await using var command = query.Command($"""
                INSERT INTO {database.Leases} (session_id, holder_id, expires_at)
                VALUES (@session, @holder, clock_timestamp() + @duration)
                ON CONFLICT (session_id, holder_id) DO UPDATE SET expires_at = EXCLUDED.expires_at
                """);
            Bind(command, hold);
            command.Parameters.AddWithValue("duration", duration);
            await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
            return session;
        }, cancellationToken);

    public Task RenewAsync(StagedArtifactHold hold, TimeSpan duration, CancellationToken cancellationToken = default)
        => database.InTransactionAsync(async query =>
        {
            await database.ReadSessionAsync(query, hold.Session, SessionLock).ConfigureAwait(false);
            await using var command = query.Command($"""
                UPDATE {database.Leases} SET expires_at = clock_timestamp() + @duration
                WHERE session_id = @session AND holder_id = @holder AND expires_at > clock_timestamp()
                """);
            Bind(command, hold);
            command.Parameters.AddWithValue("duration", duration);
            return await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false) == 1
                ? true
                : throw LeaseNotHeld();
        }, cancellationToken);

    public Task ReleaseAsync(StagedArtifactHold hold, CancellationToken cancellationToken = default)
        => database.ReadAsync(async query =>
        {
            await using var command = query.Command($"""
                DELETE FROM {database.Leases} AS lease USING {database.Sessions} AS session
                WHERE lease.session_id = @session AND lease.holder_id = @holder
                    AND session.session_id = lease.session_id AND session.owner_id = @owner
                """);
            Bind(command, hold);
            command.Parameters.AddWithValue("owner", hold.Session.OwnerId);
            return await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<StagedUploadSession> GetHeldAsync(StagedArtifactHold hold, CancellationToken cancellationToken = default)
        => database.ReadAsync(async query =>
        {
            var session = await database.ReadSessionAsync(query, hold.Session, StagedUploadDatabase.NoLock).ConfigureAwait(false);
            return await HoldsLiveLeaseAsync(query, hold).ConfigureAwait(false) ? session : throw LeaseNotHeld();
        }, cancellationToken);

    private async Task<bool> HoldsLiveLeaseAsync(PostgresCommandContext query, StagedArtifactHold hold)
    {
        await using var command = query.Command($"""
            SELECT EXISTS (SELECT 1 FROM {database.Leases}
                WHERE session_id = @session AND holder_id = @holder AND expires_at > clock_timestamp())
            """);
        Bind(command, hold);
        return await command.ExecuteScalarAsync(query.CancellationToken).ConfigureAwait(false) is true;
    }

    private static void Bind(Npgsql.NpgsqlCommand command, StagedArtifactHold hold)
    {
        command.Parameters.AddWithValue("session", hold.Session.SessionId);
        command.Parameters.AddWithValue("holder", hold.HolderId);
    }

    private static void EnsureArtifactAvailable(StagedUploadState state)
    {
        if (state == StagedUploadState.Expired)
        {
            throw new StagedUploadException(StagedUploadFailure.Expired, "The staged artifact has expired.");
        }

        if (state != StagedUploadState.Completed)
        {
            throw new StagedUploadException(StagedUploadFailure.InvalidState, "The upload has not been completed.");
        }
    }

    private static StagedUploadException LeaseNotHeld()
        => new(StagedUploadFailure.LeaseNotHeld, "The staged artifact lease is not held.");
}
