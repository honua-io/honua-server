// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Scene;

// A job outlives the request that admitted it, so every operation opens its own scope for the
// request-scoped connection provider.
internal sealed partial class PostgresSceneJobLedger(
    IServiceScopeFactory scopeFactory,
    ILogger<PostgresSceneJobLedger> logger) : ISceneJobLedger
{
    private const string LockCapacitySql = """
        SET LOCAL lock_timeout = '5s';
        SELECT pg_advisory_xact_lock(hashtextextended('honua.scene_job_ledger', 0));
        """;

    private const string StatesSql = """
        WITH job_states AS (
            SELECT l.job_id,
                   l.source_bytes,
                   COALESCE(l.output_bytes, 0) AS output_bytes,
                   CASE
                       WHEN l.reclaimed_at IS NOT NULL THEN 'reclaimed'
                       WHEN d.status = 'active' AND d.asset_root = l.asset_root THEN 'active'
                       WHEN d.dataset_id IS NOT NULL THEN 'superseded'
                       WHEN l.closed_at IS NULL AND l.lease_expires_at > clock_timestamp() THEN 'in_flight'
                       WHEN l.storage_prefix IS NOT NULL THEN 'abandoned'
                       ELSE 'empty'
                   END AS state
            FROM honua.scene_job_ledger l
            LEFT JOIN honua.scene_datasets d ON d.dataset_id = l.dataset_id
        )
        """;

    private const string OtherInFlightSql = StatesSql + """

        SELECT COUNT(*), COALESCE(SUM(source_bytes), 0)::bigint
        FROM job_states
        WHERE state = 'in_flight' AND job_id <> @job_id
        """;

    private const string OtherStoredSql = StatesSql + """

        SELECT COALESCE(SUM(output_bytes), 0)::bigint
        FROM job_states
        WHERE state IN ('active', 'superseded', 'abandoned', 'in_flight') AND job_id <> @job_id
        """;

    private const string UsageSql = StatesSql + """

        SELECT state, COUNT(*), COALESCE(SUM(source_bytes), 0)::bigint, COALESCE(SUM(output_bytes), 0)::bigint
        FROM job_states
        GROUP BY state;

        SELECT COUNT(*)
        FROM honua.scene_datasets d
        WHERE NOT EXISTS (SELECT 1 FROM honua.scene_job_ledger l WHERE l.dataset_id = d.dataset_id);
        """;

    private const string ReserveCapacitySql = """
        INSERT INTO honua.scene_job_ledger (job_id, dataset_id, source_kind, source_bytes, source_reference, lease_expires_at)
        VALUES (@job_id, @dataset_id, @source_kind, @source_bytes, @source_reference, clock_timestamp() + @lease)
        ON CONFLICT (job_id) DO UPDATE
        SET source_kind = EXCLUDED.source_kind,
            source_bytes = EXCLUDED.source_bytes,
            source_reference = EXCLUDED.source_reference,
            lease_expires_at = EXCLUDED.lease_expires_at
        WHERE scene_job_ledger.closed_at IS NULL
        """;

    private const string LeaseIsCurrentSql = """
        SELECT EXISTS (
            SELECT 1 FROM honua.scene_job_ledger
            WHERE job_id = @job_id AND closed_at IS NULL AND lease_expires_at > clock_timestamp())
        """;

    private const string ReserveOutputSql = """
        UPDATE honua.scene_job_ledger
        SET output_bytes = @output_bytes,
            output_objects = @output_objects,
            asset_root = @asset_root,
            storage_prefix = @storage_prefix
        WHERE job_id = @job_id
        """;

    private const string CloseSql = """
        UPDATE honua.scene_job_ledger
        SET closed_at = clock_timestamp(),
            outcome = @outcome,
            run_ms = @run_ms,
            output_bytes = COALESCE(@remaining_bytes, output_bytes),
            output_objects = COALESCE(@remaining_objects, output_objects),
            reclaimed_at = CASE WHEN @reclaimed THEN COALESCE(reclaimed_at, clock_timestamp()) ELSE reclaimed_at END
        WHERE job_id = @job_id AND closed_at IS NULL
        """;

    public Task<SceneLimitDiagnostic?> ReserveCapacityAsync(
        SceneJobReservation reservation,
        SceneLedgerLimits limits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(limits);
        return ReserveUnderLockAsync(
            transaction => ReserveCapacityAsync(transaction, reservation, limits, cancellationToken),
            cancellationToken);
    }

    public Task<SceneLimitDiagnostic?> ReserveOutputAsync(
        SceneOutputReservation reservation,
        SceneLedgerLimits limits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(limits);
        return ReserveUnderLockAsync(
            transaction => ReserveOutputAsync(transaction, reservation, limits, cancellationToken),
            cancellationToken);
    }

    public Task CloseAsync(SceneJobClosure closure, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(closure);
        return WithConnectionAsync(
            async connection =>
            {
                await using var command = CreateCommand(
                    connection,
                    CloseSql,
                    new NpgsqlParameter("job_id", closure.JobId),
                    new NpgsqlParameter("outcome", closure.Outcome.ToWireValue()),
                    Nullable("run_ms", (long?)closure.RunTime?.TotalMilliseconds),
                    Nullable("remaining_bytes", closure.OutputRemaining?.Bytes),
                    Nullable("remaining_objects", closure.OutputRemaining?.Count),
                    new NpgsqlParameter("reclaimed", closure.OutputReclaimed));
                return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task<SceneUsage> ReadUsageAsync(CancellationToken cancellationToken)
        => WithConnectionAsync(
            async connection =>
            {
                await using var command = CreateCommand(connection, UsageSql);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var usage = new SceneUsage();
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    usage = WithStateTotal(usage, reader);
                }

                await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                return usage with { UnmeteredScenes = reader.GetInt64(0) };
            },
            cancellationToken);

    private static SceneUsage WithStateTotal(SceneUsage usage, DbDataReader row)
    {
        var count = row.GetInt64(1);
        var output = new SceneUsageTotal(count, row.GetInt64(3));
        return row.GetString(0) switch
        {
            "in_flight" => usage with
            {
                InFlightSources = new SceneUsageTotal(count, row.GetInt64(2)),
                InFlightOutputBytes = output.Bytes,
            },
            "active" => usage with { Active = output },
            "superseded" => usage with { Superseded = output },
            "abandoned" => usage with { Abandoned = output },
            "reclaimed" => usage with { Reclaimed = output },
            _ => usage,
        };
    }

    private static async Task<SceneLimitDiagnostic?> ReserveCapacityAsync(
        DbTransaction transaction,
        SceneJobReservation reservation,
        SceneLedgerLimits limits,
        CancellationToken cancellationToken)
    {
        var (jobs, bytes) = await ReadOtherInFlightAsync(transaction, reservation.JobId, cancellationToken).ConfigureAwait(false);
        if (reservation.SourceBytes > limits.MaxInFlightBytes - bytes)
        {
            return new SceneLimitDiagnostic(SceneLimit.DeploymentInFlightBytes, limits.MaxInFlightBytes, reservation.SourceBytes);
        }

        if (jobs >= limits.MaxJobs)
        {
            return new SceneLimitDiagnostic(SceneLimit.DeploymentJobs, limits.MaxJobs, Requested: null);
        }

        await using var command = CreateCommand(
            transaction.Connection!,
            ReserveCapacitySql,
            new NpgsqlParameter("job_id", reservation.JobId),
            new NpgsqlParameter("dataset_id", reservation.DatasetId),
            new NpgsqlParameter("source_kind", reservation.SourceKind.ToWireValue()),
            new NpgsqlParameter("source_bytes", reservation.SourceBytes),
            new NpgsqlParameter("source_reference", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)reservation.SourceReference ?? DBNull.Value },
            new NpgsqlParameter("lease", limits.JobLease));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            throw new InvalidOperationException("A closed scene job cannot reserve capacity.");
        }

        return null;
    }

    private static async Task<SceneLimitDiagnostic?> ReserveOutputAsync(
        DbTransaction transaction,
        SceneOutputReservation reservation,
        SceneLedgerLimits limits,
        CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        if (!await ReadScalarAsync<bool>(connection, LeaseIsCurrentSql, reservation.JobId, cancellationToken).ConfigureAwait(false))
        {
            return new SceneLimitDiagnostic(SceneLimit.JobDuration, (long)limits.MaxJobDuration.TotalSeconds, Requested: null);
        }

        if (limits.MaxStoredBytes is { } maximum)
        {
            var stored = await ReadScalarAsync<long>(connection, OtherStoredSql, reservation.JobId, cancellationToken).ConfigureAwait(false);
            if (reservation.Bytes > maximum - stored)
            {
                return new SceneLimitDiagnostic(SceneLimit.StoredBytes, maximum, reservation.Bytes);
            }
        }

        await using var command = CreateCommand(
            connection,
            ReserveOutputSql,
            new NpgsqlParameter("job_id", reservation.JobId),
            new NpgsqlParameter("output_bytes", reservation.Bytes),
            new NpgsqlParameter("output_objects", reservation.Objects),
            new NpgsqlParameter("asset_root", reservation.AssetRoot),
            Nullable("storage_prefix", reservation.StoragePrefix));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }

    private static async Task<(long Jobs, long Bytes)> ReadOtherInFlightAsync(
        DbTransaction transaction,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            transaction.Connection!, OtherInFlightSql, new NpgsqlParameter("job_id", jobId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<T> ReadScalarAsync<T>(
        DbConnection connection,
        string sql,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, sql, new NpgsqlParameter("job_id", jobId));
        return (T)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // The totals are read by a statement that starts after the lock is held, so they include every
    // reservation committed while this one waited.
    private Task<SceneLimitDiagnostic?> ReserveUnderLockAsync(
        Func<DbTransaction, Task<SceneLimitDiagnostic?>> reserve,
        CancellationToken cancellationToken)
        => WithConnectionAsync(
            async connection =>
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using (var capacityLock = CreateCommand(connection, LockCapacitySql))
                {
                    await capacityLock.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var refusal = await reserve(transaction).ConfigureAwait(false);
                await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
                return refusal;
            },
            cancellationToken);

    private async Task<T> WithConnectionAsync<T>(
        Func<DbConnection, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var connections = scope.ServiceProvider.GetRequiredService<IPrimaryDatabaseConnectionProvider>();
            await using var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            return await operation(connection).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            Log.LedgerUnavailable(logger, ex);
            throw new ServiceUnavailableException("The scene job ledger is unavailable.", ex);
        }
    }

    private static DbCommand CreateCommand(DbConnection connection, string sql, params NpgsqlParameter[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        return command;
    }

    private static NpgsqlParameter Nullable(string name, long? value)
        => new(name, NpgsqlTypes.NpgsqlDbType.Bigint) { Value = value is { } number ? number : DBNull.Value };

    private static NpgsqlParameter Nullable(string name, string? value)
        => new(name, NpgsqlTypes.NpgsqlDbType.Text) { Value = value is null ? DBNull.Value : value };

    private static partial class Log
    {
        [LoggerMessage(EventId = 8532, Level = LogLevel.Error,
            Message = "The scene job ledger could not be reached; scene requests that need it are refused.")]
        public static partial void LedgerUnavailable(ILogger logger, Exception exception);
    }
}
