// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.Alerts;

internal sealed class PostgresAlertDispatchStore : IAlertDispatchStore
{
    // Notifications of a deleted rule are kept as evidence but are never delivered, so they are
    // neither claimed, redriven nor counted as backlog.
    private const string HasDeliverableEvent = """
        EXISTS (
            SELECT 1
            FROM honua.alert_events e
            WHERE e.event_id = d.event_id
              AND (e.source = 'ops' OR e.rule_id IS NOT NULL))
        """;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<PostgresAlertDispatchStore> _logger;

    public PostgresAlertDispatchStore(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ILogger<PostgresAlertDispatchStore> logger)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task EnqueueAsync(
        long eventId,
        ImmutableArray<AlertChannelType> channels,
        CancellationToken cancellationToken = default)
    {
        if (channels.IsDefaultOrEmpty)
        {
            return;
        }

        var channelTypes = AlertOutboxCommands.ChannelDbValues(channels);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(AlertOutboxCommands.EnqueueDispatchSql, connection);
        AlertOutboxCommands.BindEnqueue(command, eventId, channelTypes);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        AlertLog.DispatchEnqueued(_logger, channelTypes.Length, eventId);
    }

    async Task<IReadOnlyList<AlertDispatchItem>> IAlertDispatchStore.ClaimPendingAsync(
        int maxCount,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return await ClaimPendingByChannelAsync(maxCount, now, AlertChannelType.Digest, excludeChannel: true, cancellationToken).ConfigureAwait(false);
    }

    async Task<IReadOnlyList<AlertDispatchItem>> IAlertDispatchStore.ClaimPendingDigestAsync(
        int maxCount,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return await ClaimPendingByChannelAsync(maxCount, now, AlertChannelType.Digest, excludeChannel: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<AlertDispatchItem>> ClaimPendingByChannelAsync(
        int maxCount,
        DateTimeOffset now,
        AlertChannelType? channelType,
        bool excludeChannel,
        CancellationToken cancellationToken)
    {
        // status IN (0, 3) claims Pending/Failed rows that are due. The extra
        // status = 1 arm reclaims abandoned in-flight claims: a worker that
        // crashed (or threw) after claiming leaves rows wedged at Processing
        // forever, because nothing else ever re-selects status 1. The claim
        // UPDATE below stamps updated_at, so a Processing row whose updated_at
        // is older than the claim TTL has no live worker and is safe to
        // re-claim (poor man's lease, mirroring the feature-change outbox's
        // claim_expires_at + RecoverExpiredClaimsAsync pattern).
        const string sql = $"""
            WITH claim AS (
                SELECT dispatch_id
                FROM honua.alert_dispatch d
                WHERE (
                    (status IN (0, 3) AND next_attempt_at <= @now)
                    OR (status = 1 AND updated_at < @now - INTERVAL '5 minutes')
                  )
                  AND {HasDeliverableEvent}
                  AND (
                    @channel_type IS NULL
                    OR (@exclude_channel = true AND channel_type <> @channel_type)
                    OR (@exclude_channel = false AND channel_type = @channel_type)
                  )
                  -- Channel pause: never claim rows for a paused channel. Paused rows
                  -- stay enqueued and become claimable again once the channel resumes.
                  AND channel_type NOT IN (
                    SELECT channel_type FROM honua.alert_channel_state WHERE is_paused = true
                  )
                ORDER BY next_attempt_at, dispatch_id
                FOR UPDATE SKIP LOCKED
                LIMIT @max_count
            )
            UPDATE honua.alert_dispatch d
            SET status = 1,
                claim_token = gen_random_uuid(),
                updated_at = now()
            FROM claim c
            WHERE d.dispatch_id = c.dispatch_id
            RETURNING d.dispatch_id, d.event_id, d.channel_type, d.destination, d.claim_token,
                      d.status, d.attempts, d.max_attempts, d.next_attempt_at
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection, transaction);

        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        command.Parameters.AddWithValue("max_count", NpgsqlDbType.Integer, maxCount);
        command.Parameters.AddWithValue(
            "channel_type",
            NpgsqlDbType.Smallint,
            channelType is null ? DBNull.Value : channelType.Value.ToDbValue());
        command.Parameters.AddWithValue("exclude_channel", NpgsqlDbType.Boolean, excludeChannel);

        var rows = new List<AlertDispatchItem>(Math.Max(1, maxCount));
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new AlertDispatchItem
                {
                    DispatchId = reader.GetInt64(0),
                    EventId = reader.GetInt64(1),
                    ChannelType = AlertStoreConversions.ToChannelType(reader.GetInt16(2)),
                    Destination = reader.IsDBNull(3) ? null : reader.GetString(3),
                    ClaimToken = reader.GetGuid(4),
                    Status = AlertStoreConversions.ToDispatchStatus(reader.GetInt16(5)),
                    Attempts = reader.GetInt32(6),
                    MaxAttempts = reader.GetInt32(7),
                    NextAttemptAt = reader.GetFieldValue<DateTimeOffset>(8)
                });
            }
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        AlertLog.DispatchClaimed(_logger, rows.Count);
        return rows;
    }

    public async Task<int> RenewClaimsAsync(
        IReadOnlyCollection<AlertDispatchClaim> claims,
        CancellationToken cancellationToken = default)
    {
        if (claims.Count == 0)
        {
            return 0;
        }

        const string sql = """
            UPDATE honua.alert_dispatch AS d
            SET updated_at = now()
            FROM unnest(@dispatch_ids, @claim_tokens) AS c(dispatch_id, claim_token)
            WHERE d.dispatch_id = c.dispatch_id
              AND d.claim_token = c.claim_token
              AND d.status = 1
            """;

        var dispatchIds = claims.Select(static c => c.DispatchId).ToArray();
        var claimTokens = claims.Select(static c => c.ClaimToken).ToArray();
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("dispatch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, dispatchIds);
        command.Parameters.AddWithValue("claim_tokens", NpgsqlDbType.Array | NpgsqlDbType.Uuid, claimTokens);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> MarkDeliveredAsync(
        long dispatchId,
        Guid claimToken,
        DateTimeOffset deliveredAt,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE honua.alert_dispatch
            SET status = 2,
                delivered_at = @delivered_at,
                last_attempt_at = @delivered_at,
                claim_token = NULL,
                updated_at = now()
            WHERE dispatch_id = @dispatch_id AND status = 1 AND claim_token = @claim_token
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("dispatch_id", NpgsqlDbType.Bigint, dispatchId);
        command.Parameters.AddWithValue("claim_token", NpgsqlDbType.Uuid, claimToken);
        command.Parameters.AddWithValue("delivered_at", NpgsqlDbType.TimestampTz, deliveredAt);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task<bool> MarkFailedAsync(
        long dispatchId,
        Guid claimToken,
        DateTimeOffset attemptedAt,
        DateTimeOffset nextAttemptAt,
        bool deadLetter,
        string? errorMessage,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE honua.alert_dispatch
            SET status = @status,
                attempts = attempts + 1,
                next_attempt_at = @next_attempt_at,
                last_attempt_at = @attempted_at,
                last_error = @last_error,
                claim_token = NULL,
                updated_at = now()
            WHERE dispatch_id = @dispatch_id AND status = 1 AND claim_token = @claim_token
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);

        command.Parameters.AddWithValue("dispatch_id", NpgsqlDbType.Bigint, dispatchId);
        command.Parameters.AddWithValue("claim_token", NpgsqlDbType.Uuid, claimToken);
        command.Parameters.AddWithValue("status", NpgsqlDbType.Smallint, deadLetter ? AlertDispatchStatus.DeadLetter.ToDbValue() : AlertDispatchStatus.Failed.ToDbValue());
        command.Parameters.AddWithValue("next_attempt_at", NpgsqlDbType.TimestampTz, nextAttemptAt);
        command.Parameters.AddWithValue("attempted_at", NpgsqlDbType.TimestampTz, attemptedAt);
        command.Parameters.AddWithValue("last_error", NpgsqlDbType.Text, (object?)errorMessage ?? DBNull.Value);

        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;

        if (!changed)
        {
            return false;
        }

        if (deadLetter)
        {
            AlertLog.DispatchDeadLettered(_logger, dispatchId);
        }
        else
        {
            AlertLog.DispatchFailed(_logger, dispatchId, deadLetter);
        }

        return true;
    }

    // One statement: the dead-letter and the channel's streak increment commit together or not at all.
    private const string DeadLetterSql = """
        WITH dead_lettered AS (
            UPDATE honua.alert_dispatch
            SET status = @status,
                attempts = attempts + 1,
                next_attempt_at = @attempted_at,
                last_attempt_at = @attempted_at,
                last_error = @last_error,
                claim_token = NULL,
                updated_at = now()
            WHERE dispatch_id = @dispatch_id AND status = 1 AND claim_token = @claim_token
            RETURNING channel_type
        ), streak AS (
            INSERT INTO honua.alert_channel_state AS s (channel_type, consecutive_dead_letters, circuit_open_until, updated_at)
            SELECT channel_type,
                   CASE WHEN @threshold <= 1 THEN 0 ELSE 1 END,
                   CASE WHEN @threshold <= 1 THEN @open_until END,
                   now()
            FROM dead_lettered
            WHERE @counts_toward_circuit
            ON CONFLICT (channel_type) DO UPDATE
            SET consecutive_dead_letters = CASE WHEN s.consecutive_dead_letters + 1 >= @threshold
                                                THEN 0 ELSE s.consecutive_dead_letters + 1 END,
                circuit_open_until = CASE WHEN s.consecutive_dead_letters + 1 >= @threshold
                                          THEN @open_until ELSE s.circuit_open_until END,
                updated_at = now()
            RETURNING consecutive_dead_letters = 0 AND circuit_open_until = @open_until AS opened
        )
        SELECT EXISTS (SELECT 1 FROM dead_lettered), COALESCE((SELECT opened FROM streak), false)
        """;

    public async Task<AlertDeadLetterOutcome> DeadLetterAsync(AlertDeadLetter deadLetter, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(DeadLetterSql, connection);
        AddDeadLetterParameters(command, deadLetter);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!reader.GetBoolean(0))
        {
            return AlertDeadLetterOutcome.ClaimLost;
        }

        AlertLog.DispatchDeadLettered(_logger, deadLetter.DispatchId);
        return reader.GetBoolean(1) ? AlertDeadLetterOutcome.CircuitOpened : AlertDeadLetterOutcome.DeadLettered;
    }

    private static void AddDeadLetterParameters(NpgsqlCommand command, AlertDeadLetter deadLetter)
    {
        var trip = deadLetter.CircuitTrip;
        command.Parameters.AddWithValue("dispatch_id", NpgsqlDbType.Bigint, deadLetter.DispatchId);
        command.Parameters.AddWithValue("claim_token", NpgsqlDbType.Uuid, deadLetter.ClaimToken);
        command.Parameters.AddWithValue("status", NpgsqlDbType.Smallint, AlertDispatchStatus.DeadLetter.ToDbValue());
        command.Parameters.AddWithValue("attempted_at", NpgsqlDbType.TimestampTz, deadLetter.AttemptedAt);
        command.Parameters.AddWithValue("last_error", NpgsqlDbType.Text, (object?)deadLetter.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("counts_toward_circuit", NpgsqlDbType.Boolean, trip is not null);
        command.Parameters.AddWithValue("threshold", NpgsqlDbType.Integer, trip?.Threshold ?? 0);
        command.Parameters.AddWithValue("open_until", NpgsqlDbType.TimestampTz, trip is null ? DBNull.Value : trip.OpenUntil);
    }

    public async Task<bool> RescheduleAsync(
        long dispatchId,
        Guid claimToken,
        DateTimeOffset nextAttemptAt,
        CancellationToken cancellationToken = default)
    {
        // Rate-cap deferral: return the claimed (Processing) row to Pending with a
        // later next_attempt_at. Attempts are deliberately NOT incremented so the cap
        // never consumes the retry budget or dead-letters a deliverable notification.
        const string sql = """
            UPDATE honua.alert_dispatch
            SET status = 0,
                next_attempt_at = @next_attempt_at,
                claim_token = NULL,
                updated_at = now()
            WHERE dispatch_id = @dispatch_id AND status = 1 AND claim_token = @claim_token
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("dispatch_id", NpgsqlDbType.Bigint, dispatchId);
        command.Parameters.AddWithValue("claim_token", NpgsqlDbType.Uuid, claimToken);
        command.Parameters.AddWithValue("next_attempt_at", NpgsqlDbType.TimestampTz, nextAttemptAt);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task<AlertDispatchBacklog> GetBacklogAsync(CancellationToken cancellationToken = default)
    {
        // One grouped scan supplies both the per-channel projection and the aggregate
        // totals folded below. The `status <> 2` predicate lets the planner use the
        // partial active index and skip delivered rows entirely.
        const string sql = $"""
            SELECT
                d.channel_type,
                COALESCE(s.is_paused, false) AS is_paused,
                COUNT(*) FILTER (WHERE d.status IN (0, 1)) AS pending,
                COUNT(*) FILTER (WHERE d.status = 3) AS retrying,
                COUNT(*) FILTER (WHERE d.status = 4) AS dead_lettered,
                MIN(d.created_at) AS oldest_item_at
            FROM honua.alert_dispatch d
            LEFT JOIN honua.alert_channel_state s ON s.channel_type = d.channel_type
            WHERE d.status <> 2
              AND {HasDeliverableEvent}
            GROUP BY d.channel_type, s.is_paused
            ORDER BY d.channel_type
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var channels = new List<AlertDispatchChannelBacklog>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            channels.Add(new AlertDispatchChannelBacklog
            {
                ChannelType = AlertStoreConversions.ToChannelType(reader.GetInt16(0)),
                IsPaused = reader.GetBoolean(1),
                PendingCount = reader.GetInt64(2),
                RetryingCount = reader.GetInt64(3),
                DeadLetteredCount = reader.GetInt64(4),
                OldestItemAt = reader.GetFieldValue<DateTimeOffset>(5),
            });
        }

        return new AlertDispatchBacklog
        {
            PendingCount = channels.Sum(static channel => channel.PendingCount + channel.RetryingCount),
            RetryingCount = channels.Sum(static channel => channel.RetryingCount),
            DeadLetteredCount = channels.Sum(static channel => channel.DeadLetteredCount),
            OldestItemAt = channels.Count == 0 ? null : channels.Min(static channel => channel.OldestItemAt),
            Channels = channels,
        };
    }

    public async Task<int> PurgeDeliveredAsync(
        DateTimeOffset deliveredBefore,
        int batchLimit,
        CancellationToken cancellationToken = default)
    {
        if (batchLimit <= 0)
        {
            return 0;
        }

        // Bounded delete of delivered (status = 2) rows older than the retention
        // cutoff. The ix_alert_dispatch_delivered partial index serves the victim
        // selection; the LIMIT keeps each sweep's transaction short.
        const string sql = """
            WITH victims AS (
                SELECT dispatch_id
                FROM honua.alert_dispatch
                WHERE status = 2 AND delivered_at < @delivered_before
                ORDER BY delivered_at
                LIMIT @limit
            )
            DELETE FROM honua.alert_dispatch d
            USING victims v
            WHERE d.dispatch_id = v.dispatch_id
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("delivered_before", NpgsqlDbType.TimestampTz, deliveredBefore);
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, batchLimit);

        var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (deleted > 0)
        {
            AlertLog.DispatchDeliveredPurged(_logger, deleted);
        }

        return deleted;
    }

    // Re-enqueue dead-lettered rows (status = 4) for redelivery: return them to
    // Pending (0), reset the attempt counter and last error, and make them due now.
    // Bounded by @limit so one redrive pass stays a short transaction; idempotent
    // because a pass with no dead-letters updates nothing and returns 0.
    private const string RedriveAllSql = $"""
        WITH candidates AS (
            SELECT dispatch_id
            FROM honua.alert_dispatch d
            WHERE status = 4
              AND {HasDeliverableEvent}
            ORDER BY dispatch_id
            LIMIT @limit
        )
        UPDATE honua.alert_dispatch d
        SET status = 0,
            attempts = 0,
            next_attempt_at = @now,
            last_error = NULL,
            claim_token = NULL,
            updated_at = now()
        FROM candidates c
        WHERE d.dispatch_id = c.dispatch_id
        """;

    private const string RedriveUnpausedSql = $"""
        WITH candidates AS (
            SELECT dispatch_id
            FROM honua.alert_dispatch d
            WHERE status = 4
              AND {HasDeliverableEvent}
              AND channel_type NOT IN (
                  SELECT channel_type FROM honua.alert_channel_state WHERE is_paused = true
              )
            ORDER BY dispatch_id
            LIMIT @limit
        )
        UPDATE honua.alert_dispatch d
        SET status = 0,
            attempts = 0,
            next_attempt_at = @now,
            last_error = NULL,
            claim_token = NULL,
            updated_at = now()
        FROM candidates c
        WHERE d.dispatch_id = c.dispatch_id
        """;

    private readonly record struct RedriveCommand(string Sql, DateTimeOffset Now, int BatchLimit);

    public Task<int> RedriveDeadLettersAsync(
        DateTimeOffset now,
        int batchLimit,
        CancellationToken cancellationToken = default)
        => ExecuteRedriveSqlAsync(new RedriveCommand(RedriveAllSql, now, batchLimit), cancellationToken);

    public Task<int> RedriveUnpausedDeadLettersAsync(
        DateTimeOffset now,
        int batchLimit,
        CancellationToken cancellationToken = default)
        => ExecuteRedriveSqlAsync(new RedriveCommand(RedriveUnpausedSql, now, batchLimit), cancellationToken);

    private async Task<int> ExecuteRedriveSqlAsync(
        RedriveCommand commandSpec,
        CancellationToken cancellationToken)
    {
        if (commandSpec.BatchLimit <= 0)
        {
            return 0;
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(commandSpec.Sql, connection);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, commandSpec.Now);
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, commandSpec.BatchLimit);

        var redriven = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (redriven > 0)
        {
            AlertLog.DispatchDeadLettersRedriven(_logger, redriven);
        }

        return redriven;
    }

    public async Task SetChannelPausedAsync(
        AlertChannelType channel,
        bool paused,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO honua.alert_channel_state (channel_type, is_paused, paused_at, updated_at)
            VALUES (@channel_type, @is_paused, @paused_at, @updated_at)
            ON CONFLICT (channel_type) DO UPDATE
            SET is_paused = EXCLUDED.is_paused,
                paused_at = EXCLUDED.paused_at,
                updated_at = EXCLUDED.updated_at
            """;

        var channelValue = channel.ToDbValue();
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("channel_type", NpgsqlDbType.Smallint, channelValue);
        command.Parameters.AddWithValue("is_paused", NpgsqlDbType.Boolean, paused);
        command.Parameters.AddWithValue("paused_at", NpgsqlDbType.TimestampTz, paused ? now : (object)DBNull.Value);
        command.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, now);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        AlertLog.DispatchChannelPauseChanged(_logger, channelValue, paused);
    }

    public async Task<IReadOnlyDictionary<AlertChannelType, bool>> GetChannelPauseStatesAsync(
        CancellationToken cancellationToken = default)
    {
        const string sql = "SELECT channel_type, is_paused FROM honua.alert_channel_state";

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var states = new Dictionary<AlertChannelType, bool>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            states[AlertStoreConversions.ToChannelType(reader.GetInt16(0))] = reader.GetBoolean(1);
        }

        return states;
    }
}
