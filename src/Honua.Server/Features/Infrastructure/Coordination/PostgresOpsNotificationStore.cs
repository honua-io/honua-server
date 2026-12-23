// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Observability.Domain;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Honua.ControlPlane;

internal sealed record OpsNotificationSubject(string Source, string SubjectId, OpsFindingSeverity Severity);

internal readonly record struct OpsNotificationDueQuery(
    DateTimeOffset Now,
    int Limit,
    IReadOnlyList<string>? ActiveFindingSubjects = null);

internal sealed record OpsNotificationSchedule
{
    public required string Source { get; init; }
    public required string SubjectId { get; init; }
    public required Guid EpisodeId { get; init; }
    public required DateTimeOffset FirstSeenAt { get; init; }
    public required OpsFindingSeverity Severity { get; init; }
    public required int NoticeNumber { get; init; }
    public required long Revision { get; init; }
}

internal sealed record OpsFindingEpisode(DateTimeOffset FirstSeenAt, DateTimeOffset? AcknowledgedAt, string? AcknowledgedBy);

internal sealed record OpsFindingAcknowledgement(string FindingId, string Actor, DateTimeOffset At);

// When each open finding was first seen and whether an administrator acknowledged it.
internal interface IOpsFindingEpisodeReader
{
    Task<IReadOnlyDictionary<string, OpsFindingEpisode>> ReadOpenFindingEpisodesAsync(
        IReadOnlyList<string> findingIds, CancellationToken cancellationToken = default);
}

internal sealed class PostgresOpsNotificationStore(
    JobStoreDatabase database, IOptions<ControlPlaneRetentionOptions> retention) : IOpsFindingEpisodeReader
{
    private readonly string _schedules = database.Table("ops_notification_schedules");
    private readonly string _proposals = database.Table("operation_proposals");
    private readonly string _instances = database.Table("operation_instances");

    // A Warning finding notifies only if it is still open after this window, so boot and deploy transients
    // (a target group before its first task, a probe during a restart) do not email the operator.
    // Critical findings and escalations notify at once. The window lives here rather than in
    // OpsNotificationCadence because Honua.Infrastructure.Monitoring already depends on this namespace.
    internal static readonly TimeSpan WarningSettle = TimeSpan.FromMinutes(15);

    // Each replica samples some sources on its own cadence (sign-in providers every five minutes), so one replica's
    // pass can miss a finding another still reports. An episode closes only after no replica has seen it for longer.
    internal static readonly TimeSpan FindingAbsenceGrace = TimeSpan.FromMinutes(10);

    // A subject that reopens within this window continues its closed episode: same episode id, notice
    // number and next notice time, so a flapping finding still sends at most one Warning a day.
    internal static readonly TimeSpan EpisodeReopenCoolDown = TimeSpan.FromHours(24);

    internal static DateTimeOffset FirstNotice(OpsFindingSeverity severity, DateTimeOffset firstSeen)
        => severity >= OpsFindingSeverity.Critical ? firstSeen : firstSeen + WarningSettle;

    public Task<int> ExpireApprovalsAsync(int limit, CancellationToken cancellationToken = default)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            await using var command = new NpgsqlCommand($"""
                WITH candidates AS (
                    SELECT proposal_id FROM {_proposals}
                    WHERE active AND record->>'status' = '1'
                        AND now() >= COALESCE((record->>'approvalExpiresAt')::timestamptz,
                            (record->>'createdAt')::timestamptz +
                            CASE WHEN record->'autonomyMetadata'->>'severity' = '2'
                                OR (record->'autonomyMetadata'->>'severity' IS NULL AND record->'plan'->>'riskLevel' = '2')
                                THEN interval '72 hours' ELSE interval '24 hours' END)
                    ORDER BY updated_at, proposal_id LIMIT @limit FOR UPDATE SKIP LOCKED
                ), expired AS (
                    UPDATE {_proposals} AS proposal
                    SET version = version + 1, updated_at = now(), active = FALSE,
                        expires_at = now() + @proposal_retention,
                        record = (record::jsonb || jsonb_build_object('status', 10, 'updatedAt', now()))::json
                    FROM candidates WHERE proposal.proposal_id = candidates.proposal_id
                    RETURNING proposal.proposal_id, proposal.record
                ), cancelled_instances AS (
                    UPDATE {_instances} AS instance
                    SET version = version + 1, active = FALSE, expires_at = now() + @instance_retention,
                        record = (instance.record::jsonb || jsonb_build_object('status', 'Cancelled',
                            'updatedAt', now(), 'reason', 'Human approval expired without execution.'))::json
                    FROM expired WHERE instance.operation_instance_id = expired.record->'audit'->>'operationInstanceId'
                        AND instance.record->>'status' = 'RequiresApproval'
                        AND instance.record->>'proposalId' = expired.proposal_id
                )
                INSERT INTO {_schedules} AS schedule
                    (source, subject_id, episode_id, first_seen_at, severity, next_notice_at, last_seen_at)
                SELECT 'proposal', proposal_id, @episode, COALESCE((record->>'createdAt')::timestamptz, now()),
                    CASE WHEN record->'autonomyMetadata'->>'severity' = '2'
                        OR (record->'autonomyMetadata'->>'severity' IS NULL AND record->'plan'->>'riskLevel' = '2')
                        THEN 2 ELSE 1 END, now(), now()
                FROM expired
                ON CONFLICT (source, subject_id) DO UPDATE SET
                    next_notice_at = now(), last_seen_at = now(), closed_at = NULL,
                    notice_number = schedule.notice_number + 1, revision = schedule.revision + 1
                """, connection);
            command.Parameters.AddWithValue("limit", Math.Min(limit, 100));
            command.Parameters.AddWithValue("episode", Guid.NewGuid());
            command.Parameters.Add(new NpgsqlParameter("proposal_retention", NpgsqlDbType.Interval)
            { Value = retention.Value.Proposals });
            command.Parameters.Add(new NpgsqlParameter("instance_retention", NpgsqlDbType.Interval)
            { Value = retention.Value.OperationInstances });
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<int> ObserveAwaitingAsync(int limit, CancellationToken cancellationToken = default)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            await using var command = new NpgsqlCommand($"""
                INSERT INTO {_schedules} AS schedule
                    (source, subject_id, episode_id, first_seen_at, severity, next_notice_at, last_seen_at)
                SELECT 'proposal', proposal.proposal_id, @episode,
                    (proposal.record->>'createdAt')::timestamptz,
                    CASE WHEN proposal.record->'autonomyMetadata'->>'severity' = '2'
                        OR (proposal.record->'autonomyMetadata'->>'severity' IS NULL
                            AND proposal.record->'plan'->>'riskLevel' = '2') THEN 2 ELSE 1 END,
                    now(), now()
                FROM {_proposals} AS proposal
                WHERE proposal.active AND proposal.record->>'status' = '1'
                    AND NOT EXISTS (SELECT 1 FROM {_schedules} AS existing
                        WHERE existing.source = 'proposal' AND existing.subject_id = proposal.proposal_id)
                ORDER BY proposal.updated_at, proposal.proposal_id LIMIT @limit
                ON CONFLICT (source, subject_id) DO NOTHING
                """, connection);
            command.Parameters.AddWithValue("limit", Math.Min(limit, 100));
            command.Parameters.AddWithValue("episode", Guid.NewGuid());
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<bool> TryCloseAsync(OpsNotificationSchedule schedule, DateTimeOffset now,
        CancellationToken cancellationToken = default)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                UPDATE {_schedules} SET closed_at = @now, revision = revision + 1
                WHERE source = @source AND subject_id = @subject AND episode_id = @episode
                    AND revision = @revision AND closed_at IS NULL
                """, connection);
            command.Parameters.AddWithValue("source", schedule.Source);
            command.Parameters.AddWithValue("subject", schedule.SubjectId);
            command.Parameters.AddWithValue("episode", schedule.EpisodeId);
            command.Parameters.AddWithValue("revision", schedule.Revision);
            command.Parameters.AddWithValue("now", now);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        }, StatementRepeat.NotAfterSend, cancellationToken);

    public Task ObserveAsync(OpsNotificationSubject subject,
        DateTimeOffset now, CancellationToken cancellationToken = default)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                INSERT INTO {_schedules} AS schedule
                    (source, subject_id, episode_id, first_seen_at, severity, next_notice_at, last_seen_at)
                VALUES (@source, @subject, @episode, @now, @severity, @first_notice, @now)
                ON CONFLICT (source, subject_id) DO UPDATE SET
                    episode_id = CASE WHEN schedule.closed_at <= @reopen_before THEN EXCLUDED.episode_id ELSE schedule.episode_id END,
                    first_seen_at = CASE WHEN schedule.closed_at <= @reopen_before THEN @now ELSE schedule.first_seen_at END,
                    notice_number = CASE WHEN schedule.closed_at <= @reopen_before THEN 0 ELSE schedule.notice_number END,
                    next_notice_at = CASE
                        -- A new episode of a Warning waits for the settle window and for any notice still pending
                        -- from the earlier episode's daily cadence.
                        WHEN schedule.closed_at <= @reopen_before AND @first_notice > @now
                            THEN GREATEST(@first_notice, schedule.next_notice_at)
                        WHEN schedule.closed_at <= @reopen_before THEN @first_notice
                        WHEN @severity > schedule.severity THEN @now
                        WHEN @severity < schedule.severity THEN @now + interval '24 hours'
                        ELSE schedule.next_notice_at END,
                    severity = @severity,
                    -- An acknowledgement silences the episode it was given for; a new episode or an escalation is news again.
                    acknowledged_at = CASE WHEN schedule.closed_at <= @reopen_before OR @severity > schedule.severity
                        THEN NULL ELSE schedule.acknowledged_at END,
                    acknowledged_by = CASE WHEN schedule.closed_at <= @reopen_before OR @severity > schedule.severity
                        THEN NULL ELSE schedule.acknowledged_by END,
                    last_seen_at = @now, closed_at = NULL, revision = schedule.revision + 1
                """, connection);
            command.Parameters.AddWithValue("source", subject.Source);
            command.Parameters.AddWithValue("subject", subject.SubjectId);
            command.Parameters.AddWithValue("episode", Guid.NewGuid());
            command.Parameters.AddWithValue("severity", (int)subject.Severity);
            command.Parameters.AddWithValue("now", now);
            command.Parameters.AddWithValue("first_notice", FirstNotice(subject.Severity, now));
            command.Parameters.AddWithValue("reopen_before", now - EpisodeReopenCoolDown);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<IReadOnlyList<OpsNotificationSchedule>> ListDueAsync(DateTimeOffset now, int limit,
        CancellationToken cancellationToken = default)
        => ListDueCoreAsync(new(now, limit), cancellationToken);

    // Filter finding rows to subjects this replica actually observed so a replica that does not
    // see a finding cannot defer another replica's due reminder or starve actionable rows.
    public Task<IReadOnlyList<OpsNotificationSchedule>> ListDueForDispatchAsync(
        OpsNotificationDueQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query.ActiveFindingSubjects);
        return ListDueCoreAsync(query, cancellationToken);
    }

    private Task<IReadOnlyList<OpsNotificationSchedule>> ListDueCoreAsync(
        OpsNotificationDueQuery query,
        CancellationToken cancellationToken)
        => database.ExecuteAsync<IReadOnlyList<OpsNotificationSchedule>>(async (connection, _, token) =>
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(query.Limit);
            var subjectFilter = query.ActiveFindingSubjects is null
                ? string.Empty
                : " AND (source = 'proposal' OR (source = 'finding' AND subject_id = ANY(@active)))";
            await using var command = new NpgsqlCommand($"""
                SELECT source, subject_id, episode_id, first_seen_at, severity, notice_number, revision
                FROM {_schedules} WHERE closed_at IS NULL AND acknowledged_at IS NULL AND next_notice_at <= @now{subjectFilter}
                ORDER BY next_notice_at, source, subject_id LIMIT @limit
                """, connection);
            command.Parameters.AddWithValue("now", query.Now);
            command.Parameters.AddWithValue("limit", Math.Min(query.Limit, 100));
            if (query.ActiveFindingSubjects is not null)
            {
                command.Parameters.Add(new NpgsqlParameter("active", NpgsqlDbType.Array | NpgsqlDbType.Text)
                { Value = query.ActiveFindingSubjects as string[] ?? query.ActiveFindingSubjects.ToArray() });
            }
            var schedules = new List<OpsNotificationSchedule>();
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                schedules.Add(new()
                {
                    Source = reader.GetString(0),
                    SubjectId = reader.GetString(1),
                    EpisodeId = reader.GetGuid(2),
                    FirstSeenAt = reader.GetFieldValue<DateTimeOffset>(3),
                    Severity = (OpsFindingSeverity)reader.GetInt32(4),
                    NoticeNumber = reader.GetInt32(5),
                    Revision = reader.GetInt64(6)
                });
            }
            return schedules;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<bool> AcknowledgeFindingAsync(OpsFindingAcknowledgement acknowledgement,
        CancellationToken cancellationToken = default)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                UPDATE {_schedules} SET acknowledged_at = @at, acknowledged_by = @actor, revision = revision + 1
                WHERE source = 'finding' AND subject_id = @subject AND closed_at IS NULL
                """, connection);
            command.Parameters.AddWithValue("subject", acknowledgement.FindingId);
            command.Parameters.AddWithValue("actor", acknowledgement.Actor);
            command.Parameters.AddWithValue("at", acknowledgement.At);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<IReadOnlyDictionary<string, OpsFindingEpisode>> ReadOpenFindingEpisodesAsync(
        IReadOnlyList<string> findingIds, CancellationToken cancellationToken = default)
        => database.ExecuteAsync<IReadOnlyDictionary<string, OpsFindingEpisode>>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                SELECT subject_id, first_seen_at, acknowledged_at, acknowledged_by FROM {_schedules}
                WHERE source = 'finding' AND closed_at IS NULL AND subject_id = ANY(@subjects)
                """, connection);
            command.Parameters.Add(new NpgsqlParameter("subjects", NpgsqlDbType.Array | NpgsqlDbType.Text)
            { Value = findingIds.ToArray() });
            var episodes = new Dictionary<string, OpsFindingEpisode>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                episodes[reader.GetString(0)] = new(
                    reader.GetFieldValue<DateTimeOffset>(1),
                    reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3));
            }
            return episodes;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<bool> TryDeferAsync(OpsNotificationSchedule schedule, DateTimeOffset retryAt,
        CancellationToken cancellationToken = default)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                UPDATE {_schedules} SET next_notice_at = @retry, revision = revision + 1
                WHERE source = @source AND subject_id = @subject AND episode_id = @episode
                    AND revision = @revision AND closed_at IS NULL
                """, connection);
            command.Parameters.AddWithValue("source", schedule.Source);
            command.Parameters.AddWithValue("subject", schedule.SubjectId);
            command.Parameters.AddWithValue("episode", schedule.EpisodeId);
            command.Parameters.AddWithValue("revision", schedule.Revision);
            command.Parameters.AddWithValue("retry", retryAt);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        }, StatementRepeat.NotAfterSend, cancellationToken);

    public Task<bool> TryAdvanceAsync(OpsNotificationSchedule schedule, DateTimeOffset nextNoticeAt,
        CancellationToken cancellationToken = default)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                UPDATE {_schedules} SET notice_number = notice_number + 1, next_notice_at = @next,
                    revision = revision + 1
                WHERE source = @source AND subject_id = @subject AND episode_id = @episode
                    AND revision = @revision AND closed_at IS NULL
                """, connection);
            command.Parameters.AddWithValue("source", schedule.Source);
            command.Parameters.AddWithValue("subject", schedule.SubjectId);
            command.Parameters.AddWithValue("episode", schedule.EpisodeId);
            command.Parameters.AddWithValue("revision", schedule.Revision);
            command.Parameters.AddWithValue("next", nextNoticeAt);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        }, StatementRepeat.NotAfterSend, cancellationToken);

    public Task<IReadOnlyList<string>> ListMissingFindingsAsync(IReadOnlyList<string> activeSubjects, DateTimeOffset now,
        CancellationToken cancellationToken = default)
        => database.ExecuteAsync<IReadOnlyList<string>>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"SELECT subject_id FROM {_schedules} WHERE {MissingFindingPredicate}", connection);
            AddMissingFindingParameters(command, activeSubjects, now);
            var missing = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                missing.Add(reader.GetString(0));
            }
            return missing;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task CloseMissingFindingsAsync(IReadOnlyList<string> activeSubjects, DateTimeOffset now,
        CancellationToken cancellationToken = default)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"UPDATE {_schedules} SET closed_at = @now, revision = revision + 1 WHERE {MissingFindingPredicate}", connection);
            command.Parameters.AddWithValue("now", now);
            AddMissingFindingParameters(command, activeSubjects, now);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    private const string MissingFindingPredicate =
        "source = 'finding' AND closed_at IS NULL AND NOT (subject_id = ANY(@active)) AND last_seen_at <= @seen_before";

    private static void AddMissingFindingParameters(NpgsqlCommand command, IReadOnlyList<string> activeSubjects, DateTimeOffset now)
    {
        command.Parameters.AddWithValue("seen_before", now - FindingAbsenceGrace);
        command.Parameters.Add(new NpgsqlParameter("active", NpgsqlDbType.Array | NpgsqlDbType.Text)
        { Value = activeSubjects.ToArray() });
    }
}
