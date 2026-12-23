// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.ControlPlane;

internal sealed class PostgresJobWorkerPresence(JobStoreDatabase database) : IJobWorkerPresence
{
    private const string TableName = "job_worker_presence";
    private const int UnservedBatchSize = 500;

    public Task AnnounceAsync(IReadOnlyCollection<string> runtimeProfiles, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"""
                    INSERT INTO {database.Table(TableName)} (runtime_profile, last_seen_at)
                    SELECT profile, now() FROM unnest(@profiles) AS profile ORDER BY profile
                    ON CONFLICT (runtime_profile) DO UPDATE SET last_seen_at = EXCLUDED.last_seen_at
                    """,
                    connection);
                command.Parameters.Add("profiles", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = runtimeProfiles.ToArray();
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    public Task<bool> HasRecentWorkerAsync(string runtimeProfile, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"""
                    SELECT {IsServed("@profile")}
                    """,
                    connection);
                command.Parameters.AddWithValue("profile", runtimeProfile);
                AddWindows(command);
                return (bool)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    public Task<IReadOnlyList<string>> ListUnservedQueuedJobIdsAsync(
        IReadOnlyCollection<string> configuredProfiles, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            (connection, _, token) => ReadUnservedQueuedJobIdsAsync(connection, configuredProfiles, token),
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private async Task<IReadOnlyList<string>> ReadUnservedQueuedJobIdsAsync(
        NpgsqlConnection connection, IReadOnlyCollection<string> configuredProfiles, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT job.operation_id FROM {database.Table(ExecutionJobRow.TableName)} AS job
            WHERE job.status = '{nameof(ExecutionJobStatus.Queued)}'
              AND job.backend = '{ExecutionJobRow.LocalBackend}'
              AND job.runtime_profile <> '{RuntimeProfiles.Managed}'
              AND job.runtime_profile <> ALL (@configured_profiles)
              AND job.updated_at <= now() - @window
              AND NOT ({IsServed("job.runtime_profile")})
            ORDER BY job.updated_at
            LIMIT {UnservedBatchSize}
            """,
            connection);
        command.Parameters.Add("configured_profiles", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = configuredProfiles.ToArray();
        AddWindows(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var operationIds = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            operationIds.Add(reader.GetString(0));
        }

        return operationIds;
    }

    private string IsServed(string runtimeProfile) => $"""
        EXISTS (
            SELECT 1 FROM {database.Table(TableName)} AS presence
            WHERE presence.runtime_profile = {runtimeProfile} AND presence.last_seen_at > now() - @window)
        OR EXISTS (
            SELECT 1 FROM {database.Table(ExecutionJobRow.TableName)} AS worked
            WHERE worked.runtime_profile = {runtimeProfile} AND worked.backend = '{ExecutionJobRow.LocalBackend}'
              AND worked.last_heartbeat_at > now() - @unannounced_window
              AND NOT EXISTS (
                  SELECT 1 FROM {database.Table(TableName)} AS presence
                  WHERE presence.runtime_profile = {runtimeProfile}
                    AND presence.last_seen_at > worked.last_heartbeat_at - @announce_gap))
        """;

    private static void AddWindows(NpgsqlCommand command)
    {
        command.Parameters.AddWithValue("window", JobWorkerPresenceTiming.Window);
        command.Parameters.AddWithValue("unannounced_window", JobWorkerPresenceTiming.UnannouncedWorkerWindow);
        command.Parameters.AddWithValue("announce_gap", JobWorkerPresenceTiming.LongestAnnounceGap);
    }
}
