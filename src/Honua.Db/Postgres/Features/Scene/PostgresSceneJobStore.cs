// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Scene;

internal sealed partial class PostgresSceneJobStore(
    IServiceScopeFactory scopeFactory,
    ILogger<PostgresSceneJobStore> logger) : ISceneJobStore
{
    private const string SelectColumns = """
        job_id, source_kind, status, scene_id, display_name, source_reference,
        base_url, schema_name, owner_instance_id, tile_count, file_count, byte_size,
        warnings, error_code, error_message, limit_name, limit_scope, limit_maximum,
        limit_requested, cancel_requested, created_at, started_at, completed_at, updated_at
        """;

    internal const string UpsertSql = """
        INSERT INTO honua.scene_jobs (
            job_id, source_kind, status, scene_id, display_name, source_reference,
            base_url, schema_name, owner_instance_id, tile_count, file_count, byte_size,
            warnings, error_code, error_message, limit_name, limit_scope, limit_maximum,
            limit_requested, cancel_requested, created_at, started_at, completed_at, updated_at
        ) VALUES (
            @job_id, @source_kind, @status, @scene_id, @display_name, @source_reference,
            @base_url, @schema_name, @owner_instance_id, @tile_count, @file_count, @byte_size,
            @warnings, @error_code, @error_message, @limit_name, @limit_scope, @limit_maximum,
            @limit_requested, @cancel_requested, @created_at, @started_at, @completed_at, clock_timestamp()
        )
        ON CONFLICT (job_id) DO UPDATE SET
            status            = EXCLUDED.status,
            scene_id          = EXCLUDED.scene_id,
            tile_count        = EXCLUDED.tile_count,
            file_count        = EXCLUDED.file_count,
            byte_size         = EXCLUDED.byte_size,
            warnings          = EXCLUDED.warnings,
            error_code        = EXCLUDED.error_code,
            error_message     = EXCLUDED.error_message,
            limit_name        = EXCLUDED.limit_name,
            limit_scope       = EXCLUDED.limit_scope,
            limit_maximum     = EXCLUDED.limit_maximum,
            limit_requested   = EXCLUDED.limit_requested,
            cancel_requested  = scene_jobs.cancel_requested OR EXCLUDED.cancel_requested,
            started_at        = COALESCE(EXCLUDED.started_at, scene_jobs.started_at),
            completed_at      = COALESCE(EXCLUDED.completed_at, scene_jobs.completed_at),
            updated_at        = clock_timestamp()
        WHERE scene_jobs.status NOT IN ('succeeded', 'failed', 'cancelled')
          AND NOT (scene_jobs.status = 'running' AND EXCLUDED.status = 'queued')
        """;

    private const string RequestCancelSql = """
        UPDATE honua.scene_jobs
        SET cancel_requested = TRUE,
            status = CASE WHEN status = 'queued' THEN 'cancelled' ELSE status END,
            completed_at = CASE WHEN status = 'queued' THEN COALESCE(completed_at, clock_timestamp()) ELSE completed_at END,
            updated_at = clock_timestamp()
        WHERE job_id = @job_id
          AND status IN ('queued', 'running')
        """;

    private const string FailOrphanedSql = """
        UPDATE honua.scene_jobs
        SET status = 'failed',
            error_code = 'SCENE_JOB_INTERRUPTED',
            error_message = 'Scene job was interrupted before completion.',
            completed_at = COALESCE(completed_at, clock_timestamp()),
            updated_at = clock_timestamp()
        WHERE status IN ('queued', 'running')
          AND owner_instance_id IS DISTINCT FROM @owner_instance_id
          AND updated_at <= clock_timestamp() - @stale_after
        """;

    public Task UpsertAsync(SceneJobRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = UpsertSql;
            AddParameters(command, record);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<SceneJobRecord?> GetAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return Task.FromResult<SceneJobRecord?>(null);
        }

        return WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {SelectColumns} FROM honua.scene_jobs WHERE job_id = @job_id";
            command.Parameters.Add(new NpgsqlParameter("job_id", jobId));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? MapRow(reader) : null;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<SceneJobRecord>> ListAsync(
        string? sceneId = null,
        string? status = null,
        CancellationToken cancellationToken = default)
        => WithConnectionAsync<IReadOnlyList<SceneJobRecord>>(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT {SelectColumns}
                FROM honua.scene_jobs
                WHERE (@scene_id IS NULL OR LOWER(scene_id) = LOWER(@scene_id))
                  AND (@status IS NULL OR LOWER(status) = LOWER(@status))
                ORDER BY created_at DESC
                LIMIT 500
                """;
            command.Parameters.Add(NullableText("scene_id", string.IsNullOrWhiteSpace(sceneId) ? null : sceneId));
            command.Parameters.Add(NullableText("status", string.IsNullOrWhiteSpace(status) ? null : status));

            var results = new List<SceneJobRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(MapRow(reader));
            }

            return results;
        }, cancellationToken);

    public Task<SceneJobRecord?> GetLatestForSceneAsync(string sceneId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sceneId))
        {
            return Task.FromResult<SceneJobRecord?>(null);
        }

        return WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT {SelectColumns}
                FROM honua.scene_jobs
                WHERE LOWER(scene_id) = LOWER(@scene_id)
                ORDER BY created_at DESC
                LIMIT 1
                """;
            command.Parameters.Add(new NpgsqlParameter("scene_id", sceneId));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? MapRow(reader) : null;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<SceneJobRecord>> GetLatestBySceneAsync(CancellationToken cancellationToken = default)
        => WithConnectionAsync<IReadOnlyList<SceneJobRecord>>(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT DISTINCT ON (LOWER(scene_id)) {SelectColumns}
                FROM honua.scene_jobs
                WHERE scene_id IS NOT NULL
                ORDER BY LOWER(scene_id), created_at DESC
                """;
            var results = new List<SceneJobRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(MapRow(reader));
            }

            return results;
        }, cancellationToken);

    public Task<bool> RequestCancelAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return Task.FromResult(false);
        }

        return WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = RequestCancelSql;
            command.Parameters.Add(new NpgsqlParameter("job_id", jobId));
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }, cancellationToken);
    }

    public Task<bool> IsCancelRequestedAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return Task.FromResult(false);
        }

        return WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT cancel_requested FROM honua.scene_jobs WHERE job_id = @job_id";
            command.Parameters.Add(new NpgsqlParameter("job_id", jobId));
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is true;
        }, cancellationToken);
    }

    public Task<int> FailOrphanedJobsAsync(
        string activeOwnerInstanceId,
        TimeSpan staleAfter,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(activeOwnerInstanceId);
        return WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = FailOrphanedSql;
            command.Parameters.Add(new NpgsqlParameter("owner_instance_id", activeOwnerInstanceId));
            command.Parameters.Add(new NpgsqlParameter("stale_after", staleAfter));
            var count = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (count > 0)
            {
                Log.OrphansFailed(logger, count);
            }

            return count;
        }, cancellationToken);
    }

    private async Task<T> WithConnectionAsync<T>(
        Func<DbConnection, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var connections = scope.ServiceProvider.GetRequiredService<IPrimaryDatabaseConnectionProvider>();
        await using var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await operation(connection).ConfigureAwait(false);
    }

    private static void AddParameters(DbCommand command, SceneJobRecord record)
    {
        command.Parameters.Add(new NpgsqlParameter("job_id", record.JobId));
        command.Parameters.Add(new NpgsqlParameter("source_kind", record.SourceKind));
        command.Parameters.Add(new NpgsqlParameter("status", record.Status));
        command.Parameters.Add(NullableText("scene_id", record.SceneId));
        command.Parameters.Add(NullableText("display_name", record.DisplayName));
        command.Parameters.Add(NullableText("source_reference", record.SourceReference));
        command.Parameters.Add(new NpgsqlParameter("base_url", record.BaseUrl));
        command.Parameters.Add(NullableText("schema_name", record.SchemaName));
        command.Parameters.Add(NullableText("owner_instance_id", record.OwnerInstanceId));
        command.Parameters.Add(NullableInt("tile_count", record.TileCount));
        command.Parameters.Add(NullableInt("file_count", record.FileCount));
        command.Parameters.Add(NullableLong("byte_size", record.ByteSize));
        command.Parameters.Add(new NpgsqlParameter("warnings", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = record.Warnings.ToArray()
        });
        command.Parameters.Add(NullableText("error_code", record.ErrorCode));
        command.Parameters.Add(NullableText("error_message", record.ErrorMessage));
        command.Parameters.Add(NullableText("limit_name", record.Limit?.Name));
        command.Parameters.Add(NullableText("limit_scope", record.Limit?.Scope));
        command.Parameters.Add(NullableLong("limit_maximum", record.Limit?.Maximum));
        command.Parameters.Add(NullableLong("limit_requested", record.Limit?.Requested));
        command.Parameters.Add(new NpgsqlParameter("cancel_requested", record.CancelRequested));
        command.Parameters.Add(new NpgsqlParameter("created_at", record.CreatedAt));
        command.Parameters.Add(NullableTimestamp("started_at", record.StartedAt));
        command.Parameters.Add(NullableTimestamp("completed_at", record.CompletedAt));
    }

    private static SceneJobRecord MapRow(DbDataReader reader)
    {
        SceneLimitDiagnostic? limit = null;
        if (!reader.IsDBNull(15) && !reader.IsDBNull(17)
            && TryParseSceneLimit(reader.GetString(15), out var parsedLimit))
        {
            limit = new SceneLimitDiagnostic(
                parsedLimit,
                reader.GetInt64(17),
                reader.IsDBNull(18) ? null : reader.GetInt64(18));
        }

        return new SceneJobRecord
        {
            JobId = reader.GetString(0),
            SourceKind = reader.GetString(1),
            Status = reader.GetString(2),
            SceneId = reader.IsDBNull(3) ? null : reader.GetString(3),
            DisplayName = reader.IsDBNull(4) ? null : reader.GetString(4),
            SourceReference = reader.IsDBNull(5) ? null : reader.GetString(5),
            BaseUrl = reader.GetString(6),
            SchemaName = reader.IsDBNull(7) ? null : reader.GetString(7),
            OwnerInstanceId = reader.IsDBNull(8) ? null : reader.GetString(8),
            TileCount = reader.IsDBNull(9) ? null : reader.GetInt32(9),
            FileCount = reader.IsDBNull(10) ? null : reader.GetInt32(10),
            ByteSize = reader.IsDBNull(11) ? null : reader.GetInt64(11),
            Warnings = reader.IsDBNull(12) ? [] : (string[])reader.GetValue(12),
            ErrorCode = reader.IsDBNull(13) ? null : reader.GetString(13),
            ErrorMessage = reader.IsDBNull(14) ? null : reader.GetString(14),
            Limit = limit,
            CancelRequested = reader.GetBoolean(19),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(20),
            StartedAt = reader.IsDBNull(21) ? null : reader.GetFieldValue<DateTimeOffset>(21),
            CompletedAt = reader.IsDBNull(22) ? null : reader.GetFieldValue<DateTimeOffset>(22),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(23),
        };
    }

    private static bool TryParseSceneLimit(string wireValue, out SceneLimit limit)
    {
        switch (wireValue)
        {
            case "source_bytes": limit = SceneLimit.SourceBytes; return true;
            case "output_bytes": limit = SceneLimit.OutputBytes; return true;
            case "output_objects": limit = SceneLimit.OutputObjects; return true;
            case "point_count": limit = SceneLimit.PointCount; return true;
            case "preparation_duration_seconds": limit = SceneLimit.PreparationDuration; return true;
            case "job_duration_seconds": limit = SceneLimit.JobDuration; return true;
            case "admitted_jobs": limit = SceneLimit.AdmittedJobs; return true;
            case "admitted_bytes": limit = SceneLimit.AdmittedBytes; return true;
            case "deployment_jobs": limit = SceneLimit.DeploymentJobs; return true;
            case "deployment_in_flight_bytes": limit = SceneLimit.DeploymentInFlightBytes; return true;
            case "stored_bytes": limit = SceneLimit.StoredBytes; return true;
            default: limit = default; return false;
        }
    }

    private static NpgsqlParameter NullableText(string name, string? value)
        => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter NullableInt(string name, int? value)
        => new(name, NpgsqlDbType.Integer) { Value = value.HasValue ? value.Value : DBNull.Value };

    private static NpgsqlParameter NullableLong(string name, long? value)
        => new(name, NpgsqlDbType.Bigint) { Value = value.HasValue ? value.Value : DBNull.Value };

    private static NpgsqlParameter NullableTimestamp(string name, DateTimeOffset? value)
        => new(name, NpgsqlDbType.TimestampTz) { Value = value.HasValue ? value.Value : DBNull.Value };

    private static partial class Log
    {
        [LoggerMessage(EventId = 8538, Level = LogLevel.Warning,
            Message = "Marked {Count} orphaned scene job(s) as failed during recovery.")]
        public static partial void OrphansFailed(ILogger logger, int count);
    }
}
