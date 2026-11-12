// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.ControlPlane;
using Honua.Core.Features.Infrastructure.Coordination;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Orchestration;

internal sealed partial class PostgresWorkflowDefinitionStore
{
    private const string ScheduleKeyPrefix = "workflow-schedule:";
    private const string SchedulePendingKeyPrefix = "workflow-schedule-pending:";
    private const string TriggerKeyPrefix = "workflow-trigger:";
    private static readonly TimeSpan DefaultClaimRetention = TimeSpan.FromHours(24);

    private readonly string _cursors = database.Table("stream_cursors");

    // A claim is held by this store instance; the node that claims an occurrence is the one that releases it.
    private readonly string _claimOwner = Guid.NewGuid().ToString("N");

    public Task<bool> TryClaimScheduleFireAsync(
        string workflowId,
        DateTimeOffset fireTime,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        return leases.TryAcquireAsync(ScheduleClaim(workflowId, fireTime), ClaimDuration(retention), cancellationToken);
    }

    public Task ReleaseScheduleClaimAsync(
        string workflowId,
        DateTimeOffset fireTime,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        return leases.ReleaseAsync(ScheduleClaim(workflowId, fireTime), cancellationToken);
    }

    // The pending marker and the cursor are both forward only, so the later of the two is where
    // the schedule stands.
    public async Task<DateTimeOffset?> GetScheduleCursorAsync(
        string workflowId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        var position = await ReadLatestPositionAsync(
            [ScheduleKeyPrefix + workflowId, SchedulePendingKeyPrefix + workflowId],
            cancellationToken).ConfigureAwait(false);
        return position is null
            ? null
            : DateTimeOffset.Parse(position, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }

    public Task AdvanceScheduleCursorAsync(
        string workflowId,
        DateTimeOffset fireTime,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        return AdvanceCursorAsync(new StreamCursor(ScheduleKeyPrefix + workflowId, EncodeFireTime(fireTime)), cancellationToken);
    }

    public Task SetPendingScheduleCursorAsync(
        string workflowId,
        DateTimeOffset fireTime,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        return AdvanceCursorAsync(new StreamCursor(SchedulePendingKeyPrefix + workflowId, EncodeFireTime(fireTime)), cancellationToken);
    }

    public Task<string?> GetTriggerCursorAsync(
        string workflowId,
        string cursorKind,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cursorKind);
        return ReadLatestPositionAsync([TriggerCursorKey(workflowId, cursorKind)], cancellationToken);
    }

    public Task SetTriggerCursorAsync(
        string workflowId,
        string cursorKind,
        string marker,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cursorKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(marker);
        return AdvanceCursorAsync(new StreamCursor(TriggerCursorKey(workflowId, cursorKind), marker), cancellationToken);
    }

    public Task<bool> TryClaimTriggerFireAsync(
        string workflowId,
        string cursorKind,
        string marker,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(marker);
        return leases.TryAcquireAsync(
            TriggerClaim(TriggerCursorKey(workflowId, cursorKind), marker),
            ClaimDuration(retention),
            cancellationToken);
    }

    public Task ReleaseTriggerClaimAsync(
        string workflowId,
        string cursorKind,
        string marker,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(marker);
        return leases.ReleaseAsync(TriggerClaim(TriggerCursorKey(workflowId, cursorKind), marker), cancellationToken);
    }

    private Task AdvanceCursorAsync(StreamCursor cursor, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"""
                    INSERT INTO {_cursors} AS stored (cursor_key, position) VALUES (@cursor_key, @position)
                    ON CONFLICT (cursor_key) DO UPDATE SET position = EXCLUDED.position, updated_at = now()
                    WHERE stored.position < EXCLUDED.position
                    """,
                    connection);
                command.Parameters.Add(new NpgsqlParameter("cursor_key", NpgsqlDbType.Text) { Value = cursor.Key });
                command.Parameters.Add(new NpgsqlParameter("position", NpgsqlDbType.Text) { Value = cursor.Position });
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private Task<string?> ReadLatestPositionAsync(string[] cursorKeys, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"SELECT max(position) FROM {_cursors} WHERE cursor_key = ANY(@cursor_keys)",
                    connection);
                command.Parameters.Add(new NpgsqlParameter("cursor_keys", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = cursorKeys });
                return await command.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private static string[] CursorKeysOf(string workflowId) =>
    [
        ScheduleKeyPrefix + workflowId,
        SchedulePendingKeyPrefix + workflowId,
        TriggerCursorKey(workflowId, ChangeFeedCursorKind),
        TriggerCursorKey(workflowId, ObjectStoreCursorKind)
    ];

    // Fixed-width UTC round-trip text, so byte order is time order.
    private static string EncodeFireTime(DateTimeOffset fireTime)
        => fireTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static TimeSpan ClaimDuration(TimeSpan retention)
        => retention > TimeSpan.Zero ? retention : DefaultClaimRetention;

    // One claim per occurrence minute, so sub-minute clock skew between nodes still yields one key.
    private LeaseClaim ScheduleClaim(string workflowId, DateTimeOffset fireTime)
        => new(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{ScheduleKeyPrefix}{workflowId}:{fireTime.ToUniversalTime().ToUnixTimeSeconds() / 60L}"),
            _claimOwner);

    // The marker is hashed so that a long object-store key still makes a short lease key.
    private LeaseClaim TriggerClaim(string triggerCursorKey, string marker)
        => new(
            string.Concat(triggerCursorKey, ":", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(marker)))),
            _claimOwner);

    private static string TriggerCursorKey(string workflowId, string cursorKind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cursorKind);
        return string.Concat(TriggerKeyPrefix, cursorKind, ":", workflowId);
    }

    private readonly record struct StreamCursor(string Key, string Position);
}
