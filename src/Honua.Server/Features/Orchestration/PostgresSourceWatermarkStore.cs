// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Migration.Watermark;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Orchestration;

// A timestamp mark never moves back: when both the stored and the requested value are timestamps
// and the requested one is not later, the stored mark is kept and only updated_at changes.
internal sealed class PostgresSourceWatermarkStore(JobStoreDatabase database) : ISourceWatermarkStore
{
    private const string Regresses =
        "(stored.value_ticks IS NOT NULL AND EXCLUDED.value_ticks IS NOT NULL AND EXCLUDED.value_ticks <= stored.value_ticks)";

    private readonly string _watermarks = database.Table("source_watermarks");

    private readonly string _advance = $"""
        INSERT INTO {database.Table("source_watermarks")} AS stored (pipeline_id, source_id, kind, value, value_ticks, updated_at)
        VALUES (@pipeline_id, @source_id, @kind, @value, @value_ticks, @updated_at)
        ON CONFLICT (pipeline_id, source_id) DO UPDATE SET
            kind = CASE WHEN {Regresses} THEN stored.kind ELSE EXCLUDED.kind END,
            value = CASE WHEN {Regresses} THEN stored.value ELSE EXCLUDED.value END,
            value_ticks = CASE WHEN {Regresses} THEN stored.value_ticks ELSE EXCLUDED.value_ticks END,
            updated_at = EXCLUDED.updated_at
        RETURNING kind, value, updated_at
        """;

    public Task<SourceWatermark?> GetAsync(
        string pipelineId,
        string sourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipelineId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        var key = new SourceWatermark { PipelineId = pipelineId, SourceId = sourceId, Kind = WatermarkKind.EditTimestamp };
        return database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"SELECT kind, value, updated_at FROM {_watermarks} WHERE pipeline_id = @pipeline_id AND source_id = @source_id",
                    connection);
                AddKey(command, key);
                return await ReadRowAsync(command, key, token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);
    }

    public async Task<SourceWatermark> AdvanceAsync(
        SourceWatermark watermark,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(watermark);
        ArgumentException.ThrowIfNullOrWhiteSpace(watermark.PipelineId);
        ArgumentException.ThrowIfNullOrWhiteSpace(watermark.SourceId);
        var merged = await database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(_advance, connection);
                AddKey(command, watermark);
                command.Parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Text) { Value = watermark.Kind.ToString() });
                command.Parameters.Add(new NpgsqlParameter("value", NpgsqlDbType.Text) { Value = (object?)watermark.Value ?? DBNull.Value });
                command.Parameters.Add(new NpgsqlParameter("value_ticks", NpgsqlDbType.Bigint)
                {
                    Value = (object?)watermark.AsTimestamp()?.UtcTicks ?? DBNull.Value
                });
                command.Parameters.Add(new NpgsqlParameter("updated_at", NpgsqlDbType.TimestampTz)
                {
                    Value = (object?)watermark.UpdatedAt?.ToUniversalTime() ?? DBNull.Value
                });
                return await ReadRowAsync(command, watermark, token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken).ConfigureAwait(false);
        return merged ?? throw new InvalidOperationException("The watermark upsert returned no row.");
    }

    public Task ClearAsync(
        string pipelineId,
        string sourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipelineId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        return database.ExecuteAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"DELETE FROM {_watermarks} WHERE pipeline_id = @pipeline_id AND source_id = @source_id",
                    connection);
                command.Parameters.Add(new NpgsqlParameter("pipeline_id", NpgsqlDbType.Text) { Value = pipelineId });
                command.Parameters.Add(new NpgsqlParameter("source_id", NpgsqlDbType.Text) { Value = sourceId });
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);
    }

    private static async Task<SourceWatermark?> ReadRowAsync(
        NpgsqlCommand command,
        SourceWatermark key,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return key with
        {
            Kind = Enum.TryParse<WatermarkKind>(reader.GetString(0), out var kind) ? kind : WatermarkKind.EditTimestamp,
            Value = reader.IsDBNull(1) || reader.GetString(1).Length == 0 ? null : reader.GetString(1),
            UpdatedAt = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2)
        };
    }

    private static void AddKey(NpgsqlCommand command, SourceWatermark key)
    {
        command.Parameters.Add(new NpgsqlParameter("pipeline_id", NpgsqlDbType.Text) { Value = key.PipelineId });
        command.Parameters.Add(new NpgsqlParameter("source_id", NpgsqlDbType.Text) { Value = key.SourceId });
    }
}
