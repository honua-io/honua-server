// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    private static readonly TimeSpan DefaultSessionLease = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MaxSessionLease = TimeSpan.FromHours(24);

    private readonly record struct SessionTelemetryEvent
    {
        public Activity? Activity { get; init; }
        public required string Operation { get; init; }
        public required string Outcome { get; init; }
        public required long Started { get; init; }
        public string? Mode { get; init; }
        public Exception? Error { get; init; }
    }

    private static void RecordSessionOutcome(SessionTelemetryEvent telemetry)
    {
        telemetry.Activity?.SetTag("honua.version.outcome", telemetry.Outcome);
        if (telemetry.Error is { } ex)
        {
            telemetry.Activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
        }
        else if (!string.Equals(telemetry.Outcome, "locked", StringComparison.Ordinal))
        {
            telemetry.Activity?.SetStatus(ActivityStatusCode.Ok);
        }

        PostgresVersionManagerTelemetry.RecordOperation(new PostgresVersionManagerTelemetry.OperationMetric
        {
            Operation = telemetry.Operation,
            Outcome = telemetry.Outcome,
            Duration = Stopwatch.GetElapsedTime(telemetry.Started),
            Mode = telemetry.Mode,
        });
    }

    public async Task<VersionSessionInfo> StartSessionAsync(
        VersionSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var modeTag = PostgresVersionManagerTelemetry.ModeTag(request.Mode);
        using var activity = PostgresVersionManagerTelemetry.StartActivity("Version.Session.Start", request.VersionId, _lockScope);
        activity?.SetTag("honua.version.session_mode", modeTag);

        try
        {
            var session = await StartSessionCoreAsync(request, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.version.session_id", session.SessionId.ToString());
            activity?.SetTag("honua.version.moment", session.Moment);
            RecordSessionOutcome(new SessionTelemetryEvent { Activity = activity, Operation = "session.start", Outcome = "ok", Started = started, Mode = modeTag });
            PostgresVersionManagerTelemetry.LogSessionStarted(_logger, request.Mode, session);
            return session;
        }
        catch (VersionLockedException)
        {
            RecordSessionOutcome(new SessionTelemetryEvent { Activity = activity, Operation = "session.start", Outcome = "locked", Started = started, Mode = modeTag });
            PostgresVersionManagerTelemetry.LogSessionLocked(_logger, request.Mode, request.VersionId);
            throw;
        }
        catch (Exception ex)
        {
            RecordSessionOutcome(new SessionTelemetryEvent { Activity = activity, Operation = "session.start", Outcome = "error", Started = started, Mode = modeTag, Error = ex });
            throw;
        }
    }

    private async Task<VersionSessionInfo> StartSessionCoreAsync(
        VersionSessionRequest request,
        CancellationToken cancellationToken)
    {
        var owner = NormalizeOwner(request.Owner);
        var lease = ResolveSessionLease(request.LeaseDuration);
        await CatchUpPrefixAsync(cancellationToken).ConfigureAwait(false);

        var (txConnection, dbTransaction) = await _connectionProvider
            .OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        await using var txScope = txConnection;
        var connection = txConnection.RequireNpgsqlConnection();
        var transaction = (NpgsqlTransaction)dbTransaction;
        await using var transactionScope = transaction;

        var ctx = new SessionTx(connection, transaction, request.VersionId);
        var (state, moment) = await LockActiveVersionAsync(ctx, cancellationToken).ConfigureAwait(false);
        await PruneExpiredSessionsAsync(ctx, cancellationToken).ConfigureAwait(false);

        var session = request.Mode == VersionSessionMode.Edit
            ? await AcquireEditSessionAsync(ctx, new EditSessionAttempt
            {
                Owner = owner,
                SessionId = request.SessionId,
                State = state,
                Moment = moment,
                Lease = lease,
            }, cancellationToken).ConfigureAwait(false)
            : await AcquireReadSessionAsync(ctx, new ReadSessionAttempt
            {
                Owner = owner,
                SessionId = request.SessionId,
                Moment = moment,
                Lease = lease,
            }, cancellationToken).ConfigureAwait(false);

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    private async Task CatchUpPrefixAsync(CancellationToken cancellationToken)
    {
        await using var publisher = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        _ = await FeatureChangePrefix.CatchUpAsync(publisher, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> StopSessionAsync(
        VersionStopSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var modeTag = PostgresVersionManagerTelemetry.ModeTag(request.Mode);
        using var activity = PostgresVersionManagerTelemetry.StartActivity("Version.Session.Stop", request.VersionId, _lockScope);
        activity?.SetTag("honua.version.session_mode", modeTag);

        try
        {
            var removed = await StopSessionCoreAsync(request, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.version.session_removed", removed);
            RecordSessionOutcome(new SessionTelemetryEvent { Activity = activity, Operation = "session.stop", Outcome = removed ? "removed" : "not_found", Started = started, Mode = modeTag });
            if (removed)
            {
                PostgresVersionManagerTelemetry.LogSessionRemoved(_logger, request.Mode, request.VersionId);
            }
            else
            {
                PostgresVersionManagerTelemetry.LogSessionStopNotFound(_logger, request.Mode, request.VersionId);
            }

            return removed;
        }
        catch (Exception ex)
        {
            RecordSessionOutcome(new SessionTelemetryEvent { Activity = activity, Operation = "session.stop", Outcome = "error", Started = started, Mode = modeTag, Error = ex });
            throw;
        }
    }

    private async Task<bool> StopSessionCoreAsync(VersionStopSessionRequest request, CancellationToken cancellationToken)
    {
        var owner = NormalizeOwner(request.Owner);
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        var sql = request.SessionId.HasValue
            ? "DELETE FROM honua.version_sessions WHERE session_id = @sid AND version_id = @version AND mode = @mode AND LOWER(owner) = LOWER(@owner)"
            : "DELETE FROM honua.version_sessions WHERE version_id = @version AND mode = @mode AND LOWER(owner) = LOWER(@owner)";

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("version", request.VersionId);
        command.Parameters.AddWithValue("mode", (short)request.Mode);
        command.Parameters.AddWithValue("owner", owner);
        if (request.SessionId is { } sid)
        {
            command.Parameters.AddWithValue("sid", sid);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    public async Task<IReadOnlyList<VersionSessionInfo>> GetActiveSessionsAsync(
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        using var activity = PostgresVersionManagerTelemetry.StartActivity("Version.Session.List", versionId, _lockScope);

        try
        {
            var result = await GetActiveSessionsCoreAsync(versionId, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.version.session_count", result.Count);
            activity?.SetTag("honua.version.outcome", "ok");
            activity?.SetStatus(ActivityStatusCode.Ok);
            PostgresVersionManagerTelemetry.RecordOperation(new PostgresVersionManagerTelemetry.OperationMetric
            {
                Operation = "session.list",
                Outcome = "ok",
                Duration = Stopwatch.GetElapsedTime(started),
            });
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetTag("honua.version.outcome", "error");
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            PostgresVersionManagerTelemetry.RecordOperation(new PostgresVersionManagerTelemetry.OperationMetric
            {
                Operation = "session.list",
                Outcome = "error",
                Duration = Stopwatch.GetElapsedTime(started),
            });
            throw;
        }
    }

    private async Task<IReadOnlyList<VersionSessionInfo>> GetActiveSessionsCoreAsync(
        Guid versionId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            SELECT session_id, version_id, mode, owner, acquired_at, last_heartbeat_at, expires_at, moment
            FROM honua.version_sessions
            WHERE version_id = @version AND expires_at > now()
            ORDER BY mode DESC, acquired_at
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("version", versionId);

        var sessions = ImmutableArray.CreateBuilder<VersionSessionInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sessions.Add(ReadSession(reader));
        }

        return sessions.ToImmutable();
    }

    public async Task<VersionPurgeLockResult> PurgeLockAsync(
        VersionPurgeLockRequest request,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var ownerFilter = string.IsNullOrWhiteSpace(request.LockOwnerFilter) ? null : request.LockOwnerFilter.Trim();
        using var activity = PostgresVersionManagerTelemetry.StartActivity("Version.Session.PurgeLock", request.VersionId, _lockScope);
        activity?.SetTag("honua.version.owner_filtered", ownerFilter is not null);

        try
        {
            var result = await PurgeLockCoreAsync(request, ownerFilter, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.version.purged_count", result.PurgedSessionCount);
            activity?.SetTag("honua.version.lock_released", result.LockReleased);
            RecordSessionOutcome(new SessionTelemetryEvent { Activity = activity, Operation = "session.purge_lock", Outcome = result.LockReleased ? "released" : "noop", Started = started });
            PostgresVersionManagerTelemetry.RecordSessionsPurged(result.PurgedSessionCount);
            if (ownerFilter is not null)
            {
                PostgresVersionManagerTelemetry.LogLockPurgedForOwner(_logger, request.VersionId, result.PurgedSessionCount);
            }
            else
            {
                PostgresVersionManagerTelemetry.LogLockPurgedAll(_logger, request.VersionId, result.PurgedSessionCount);
            }

            return result;
        }
        catch (Exception ex)
        {
            RecordSessionOutcome(new SessionTelemetryEvent { Activity = activity, Operation = "session.purge_lock", Outcome = "error", Started = started, Error = ex });
            throw;
        }
    }

    private async Task<VersionPurgeLockResult> PurgeLockCoreAsync(
        VersionPurgeLockRequest request,
        string? ownerFilter,
        CancellationToken cancellationToken)
    {
        _ = NormalizeOwner(request.PurgedBy);

        var (txConnection, dbTransaction) = await _connectionProvider
            .OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        await using var txScope = txConnection;
        var connection = txConnection.RequireNpgsqlConnection();
        var transaction = (NpgsqlTransaction)dbTransaction;
        await using var transactionScope = transaction;

        var ctx = new SessionTx(connection, transaction, request.VersionId);
        var (_, moment) = await LockActiveVersionAsync(ctx, cancellationToken).ConfigureAwait(false);

        var sql = ownerFilter is null
            ? "DELETE FROM honua.version_sessions WHERE version_id = @version"
            : "DELETE FROM honua.version_sessions WHERE version_id = @version AND LOWER(owner) = LOWER(@owner)";

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("version", request.VersionId);
        if (ownerFilter is not null)
        {
            command.Parameters.AddWithValue("owner", ownerFilter);
        }

        var purged = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return new VersionPurgeLockResult
        {
            PurgedSessionCount = purged,
            LockReleased = purged > 0,
            Moment = moment,
        };
    }

    internal static async Task EnsureNoBlockingEditSessionAsync(
        SessionGuard guard,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT owner
            FROM honua.version_sessions
            WHERE version_id = @version AND mode = 1 AND expires_at > now()
            LIMIT 1
            """, guard.Connection, guard.Transaction);
        command.Parameters.AddWithValue("version", guard.VersionId);

        var holderObj = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (holderObj is not string holder)
        {
            return;
        }

        if (guard.CallerOwner is null ||
            !string.Equals(holder, guard.CallerOwner.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new VersionLockedException(guard.VersionId);
        }
    }

    private static async Task<VersionSessionInfo> AcquireEditSessionAsync(
        SessionTx ctx,
        EditSessionAttempt attempt,
        CancellationToken cancellationToken)
    {
        if (attempt.State is VersionState.Reconciling or VersionState.Posting)
        {
            throw new VersionLockedException(ctx.VersionId);
        }

        var existing = await FindActiveEditSessionAsync(ctx, cancellationToken).ConfigureAwait(false);
        if (existing is { } current)
        {
            var sameOwner = string.Equals(current.Owner, attempt.Owner, StringComparison.OrdinalIgnoreCase);
            var sameSession = !attempt.SessionId.HasValue || attempt.SessionId.Value == current.SessionId;
            if (!sameOwner || !sameSession)
            {
                throw new VersionLockedException(ctx.VersionId);
            }

            return await RenewSessionAsync(ctx, new SessionRenewal(current.SessionId, attempt.Lease), cancellationToken)
                .ConfigureAwait(false) ?? throw new VersionLockedException(ctx.VersionId);
        }

        return await InsertSessionAsync(ctx, new NewSessionRow
        {
            Owner = attempt.Owner,
            Mode = VersionSessionMode.Edit,
            Moment = attempt.Moment,
            Lease = attempt.Lease,
        }, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<VersionSessionInfo> AcquireReadSessionAsync(
        SessionTx ctx,
        ReadSessionAttempt attempt,
        CancellationToken cancellationToken)
    {
        if (attempt.SessionId is { } existingId)
        {
            var renewed = await RenewOwnedReadSessionAsync(ctx, new OwnedReadRenewal(existingId, attempt), cancellationToken)
                .ConfigureAwait(false);
            if (renewed is { } session)
            {
                return session;
            }
        }

        return await InsertSessionAsync(ctx, new NewSessionRow
        {
            Owner = attempt.Owner,
            Mode = VersionSessionMode.Read,
            Moment = attempt.Moment,
            Lease = attempt.Lease,
        }, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<(VersionState State, long BranchGeneration)> LockActiveVersionAsync(
        SessionTx ctx,
        CancellationToken cancellationToken)
    {
        var (state, storedGeneration) = await LockVersionRowAsync(ctx, cancellationToken).ConfigureAwait(false);
        var branchGeneration = await ResolveEffectiveBranchGenerationAsync(
            new VersionCommandScope(ctx.Connection, ctx.Transaction),
            (ctx.VersionId, storedGeneration),
            cancellationToken).ConfigureAwait(false);
        return (state, branchGeneration);
    }

    private static async Task<(VersionState State, long StoredBranchGeneration)> LockVersionRowAsync(
        SessionTx ctx,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT state, branch_gen
            FROM honua.gdb_versions
            WHERE version_id = @id AND state <> 3
            FOR UPDATE
            """, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("id", ctx.VersionId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Version {ctx.VersionId} does not exist.");
        }

        return ((VersionState)reader.GetInt16(0), reader.GetInt64(1));
    }

    private static async Task PruneExpiredSessionsAsync(SessionTx ctx, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM honua.version_sessions WHERE version_id = @version AND expires_at <= now()",
            ctx.Connection,
            ctx.Transaction);
        command.Parameters.AddWithValue("version", ctx.VersionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<VersionSessionInfo?> FindActiveEditSessionAsync(
        SessionTx ctx,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT session_id, version_id, mode, owner, acquired_at, last_heartbeat_at, expires_at, moment
            FROM honua.version_sessions
            WHERE version_id = @version AND mode = 1 AND expires_at > now()
            LIMIT 1
            """, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("version", ctx.VersionId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSession(reader) : null;
    }

    private readonly record struct SessionRenewal(Guid SessionId, TimeSpan Lease);

    private readonly record struct OwnedReadRenewal(Guid SessionId, ReadSessionAttempt Attempt);

    private static async Task<VersionSessionInfo?> RenewSessionAsync(
        SessionTx ctx,
        SessionRenewal renewal,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE honua.version_sessions
            SET last_heartbeat_at = now(), expires_at = now() + @ttl
            WHERE session_id = @sid AND version_id = @version
            RETURNING session_id, version_id, mode, owner, acquired_at, last_heartbeat_at, expires_at, moment
            """, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("sid", renewal.SessionId);
        command.Parameters.AddWithValue("version", ctx.VersionId);
        command.Parameters.AddWithValue("ttl", renewal.Lease);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSession(reader) : null;
    }

    private static async Task<VersionSessionInfo?> RenewOwnedReadSessionAsync(
        SessionTx ctx,
        OwnedReadRenewal renewal,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE honua.version_sessions
            SET last_heartbeat_at = now(), expires_at = now() + @ttl
            WHERE session_id = @sid AND version_id = @version AND mode = 0 AND LOWER(owner) = LOWER(@owner)
            RETURNING session_id, version_id, mode, owner, acquired_at, last_heartbeat_at, expires_at, moment
            """, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("sid", renewal.SessionId);
        command.Parameters.AddWithValue("version", ctx.VersionId);
        command.Parameters.AddWithValue("owner", renewal.Attempt.Owner);
        command.Parameters.AddWithValue("ttl", renewal.Attempt.Lease);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSession(reader) : null;
    }

    private static async Task<VersionSessionInfo> InsertSessionAsync(
        SessionTx ctx,
        NewSessionRow row,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO honua.version_sessions (version_id, mode, owner, expires_at, moment)
            VALUES (@version, @mode, @owner, now() + @ttl, @moment)
            RETURNING session_id, version_id, mode, owner, acquired_at, last_heartbeat_at, expires_at, moment
            """, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("version", ctx.VersionId);
        command.Parameters.AddWithValue("mode", (short)row.Mode);
        command.Parameters.AddWithValue("owner", row.Owner);
        command.Parameters.AddWithValue("ttl", row.Lease);
        command.Parameters.AddWithValue("moment", row.Moment);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Failed to create branch version session.");
        }

        return ReadSession(reader);
    }
}
