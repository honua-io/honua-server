// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed class PostgresTemporalHistoryStore : ITemporalHistoryStore
{
    internal const string GetFeatureRevisionsSql = """
        SELECT generation, objectid, operation, changed_at, actor, source, operation_name, source_id
        FROM honua.feature_changes
        WHERE layer_id = $1 AND version_id IS NULL AND objectid = $2 AND generation > $3 AND generation <= $4
        ORDER BY generation ASC
        LIMIT $5
        """;

    internal const string GetChangesInWindowSql = """
        WITH ids AS (
            SELECT DISTINCT objectid
            FROM honua.feature_changes
            WHERE layer_id = $1 AND version_id IS NULL AND generation > $2 AND generation <= $3 AND objectid > $4
            ORDER BY objectid ASC
            LIMIT $5
        )
        SELECT fc.generation, fc.objectid, fc.operation, fc.changed_at,
               fc.actor, fc.source, fc.operation_name, fc.source_id
        FROM honua.feature_changes fc
        JOIN ids ON ids.objectid = fc.objectid
        WHERE fc.layer_id = $1 AND fc.version_id IS NULL AND fc.generation > $2 AND fc.generation <= $3
        ORDER BY fc.objectid ASC, fc.generation ASC
        """;

    // The image before a feature's first change in the window and after its last one. EWKB equality compares
    // every ordinate, Z and M included, so a height-only edit counts as a geometry change.
    internal const string GetUpdateImagesSql = """
        SELECT ids.objectid,
               first_change.pre_attributes::text,
               last_change.committed_attributes::text,
               CASE
                   WHEN first_change.pre_attributes IS NULL OR last_change.committed_attributes IS NULL THEN NULL
                   ELSE ST_AsEWKB(first_change.pre_geometry) IS DISTINCT FROM ST_AsEWKB(last_change.committed_geometry)
               END
        FROM unnest($4::bigint[]) AS ids(objectid)
        CROSS JOIN LATERAL (
            SELECT fc.pre_attributes, fc.pre_geometry
            FROM honua.feature_changes fc
            WHERE fc.layer_id = $1 AND fc.version_id IS NULL AND fc.objectid = ids.objectid
              AND fc.generation > $2 AND fc.generation <= $3
            ORDER BY fc.generation ASC, fc.change_id ASC
            LIMIT 1
        ) AS first_change
        CROSS JOIN LATERAL (
            SELECT fc.committed_attributes, fc.committed_geometry
            FROM honua.feature_changes fc
            WHERE fc.layer_id = $1 AND fc.version_id IS NULL AND fc.objectid = ids.objectid
              AND fc.generation > $2 AND fc.generation <= $3
            ORDER BY fc.generation DESC, fc.change_id DESC
            LIMIT 1
        ) AS last_change
        """;

    // A feature's state at each end of the window, kept when the two differ: its first change holds the earlier
    // state and its last change the later one. A state the log did not keep counts as different.
    private const string DifferingFeaturesCte = """
        WITH first_change AS (
            SELECT DISTINCT ON (objectid) objectid, operation <> 1 AS existed, pre_attributes, pre_geometry
            FROM honua.feature_changes
            WHERE layer_id = $1 AND version_id IS NULL AND generation > $2 AND generation <= $3
            ORDER BY objectid, generation ASC, change_id ASC
        ),
        last_change AS (
            SELECT DISTINCT ON (objectid) objectid, operation <> 3 AS remains, committed_attributes, committed_geometry
            FROM honua.feature_changes
            WHERE layer_id = $1 AND version_id IS NULL AND generation > $2 AND generation <= $3
            ORDER BY objectid, generation DESC, change_id DESC
        ),
        states AS (
            SELECT objectid, existed, remains, pre_attributes, pre_geometry,
                   pre_attributes IS NULL OR committed_attributes IS NULL AS image_missing,
                   pre_attributes IS DISTINCT FROM committed_attributes AS attributes_differ,
                   ST_AsEWKB(pre_geometry) IS DISTINCT FROM ST_AsEWKB(committed_geometry) AS geometry_differs
            FROM first_change JOIN last_change USING (objectid)
        ),
        differing AS (
            SELECT * FROM states
            WHERE existed <> remains OR (existed AND (image_missing OR attributes_differ OR geometry_differs))
        )
        """;

    internal const string MeasureRollbackSql = DifferingFeaturesCte + """

        SELECT COUNT(*)::INT,
               (COUNT(*) FILTER (WHERE existed AND NOT remains))::INT,
               (COUNT(*) FILTER (WHERE existed AND pre_attributes IS NULL))::INT
        FROM differing
        """;

    internal const string GetRollbackFeaturesSql = DifferingFeaturesCte + """

        SELECT objectid, existed, remains, pre_attributes::text, ST_AsEWKB(pre_geometry), geometry_differs
        FROM differing
        ORDER BY objectid
        """;

    internal const string CountChangedFeaturesSql = """
        SELECT COUNT(DISTINCT objectid)
        FROM honua.feature_changes
        WHERE layer_id = $1 AND version_id IS NULL AND generation > $2 AND generation <= $3
        """;

    // Compaction can drop the layer's newest rows at or before the timestamp. Once any layer's first change after
    // the compacted range is at or before it, the timestamp covers that whole range.
    internal const string ResolveTimestampCheckpointSql = """
        SELECT MAX(reached.generation)
        FROM (
            SELECT generation
            FROM honua.feature_changes
            WHERE layer_id = $1 AND version_id IS NULL AND changed_at <= $2 AND generation <= $3
            UNION ALL
            SELECT compaction.compacted_through
            FROM honua.feature_change_prefix AS compaction
            WHERE compaction.singleton AND compaction.compacted_through <= $3
              AND (SELECT retained.changed_at
                   FROM honua.feature_changes AS retained
                   WHERE retained.generation > compaction.compacted_through
                   ORDER BY retained.generation
                   LIMIT 1) <= $2
        ) AS reached
        """;

    internal const string ResolveAttributionCheckpointSql = """
        SELECT MAX(generation)
        FROM honua.feature_changes
        WHERE layer_id = $1 AND version_id IS NULL AND source_id = $2 AND generation <= $3
        """;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;

    public PostgresTemporalHistoryStore(IAdoNetDatabaseConnectionProvider connectionProvider)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
    }

    public async Task<IReadOnlyList<TemporalChangeRecord>> GetFeatureRevisionsAsync(
        TemporalFeatureRevisionQuery query,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(GetFeatureRevisionsSql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, query.StorageLayerId);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, query.ObjectId);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, query.AfterGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, query.ThroughGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, query.Limit);

        return await ReadRecordsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TemporalChangeRecord>> GetChangesInWindowAsync(
        int storageLayerId,
        long fromGeneration,
        long toGeneration,
        long afterObjectId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        // Page by distinct object id: select rows for the first <limit> object ids greater than the cursor
        // within the window, preserving every revision per feature so the caller can collapse them.
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(GetChangesInWindowSql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, storageLayerId);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, fromGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, toGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, afterObjectId);
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, limit);

        return await ReadRecordsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TemporalUpdateImages>> GetUpdateImagesAsync(
        TemporalUpdateImageQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.ObjectIds.Count == 0)
        {
            return Array.Empty<TemporalUpdateImages>();
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(GetUpdateImagesSql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, query.StorageLayerId);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, query.FromGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, query.ToGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Bigint, query.ObjectIds.ToArray());

        var images = new List<TemporalUpdateImages>(query.ObjectIds.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            images.Add(new TemporalUpdateImages
            {
                ObjectId = reader.GetInt64(0),
                AttributesBefore = await ReadJsonAsync(reader, 1, cancellationToken).ConfigureAwait(false),
                AttributesAfter = await ReadJsonAsync(reader, 2, cancellationToken).ConfigureAwait(false),
                GeometryChanged = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetBoolean(3)
            });
        }

        return images;
    }

    private static async Task<JsonElement?> ReadJsonAsync(NpgsqlDataReader reader, int ordinal, CancellationToken cancellationToken)
    {
        if (await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        using var document = JsonDocument.Parse(reader.GetString(ordinal));
        return document.RootElement.Clone();
    }

    public async Task<int> CountChangedFeaturesAsync(
        int storageLayerId,
        long fromGeneration,
        long toGeneration,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(CountChangedFeaturesSql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, storageLayerId);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, fromGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, toGeneration);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long count ? (int)count : 0;
    }

    public async Task<TemporalRollbackScope> MeasureRollbackAsync(
        TemporalGenerationWindow window,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateWindowCommand(MeasureRollbackSql, connection, window);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new TemporalRollbackScope
        {
            DifferingFeatures = reader.GetInt32(0),
            DeletedFeatures = reader.GetInt32(1),
            FeaturesWithoutImage = reader.GetInt32(2)
        };
    }

    public async Task<IReadOnlyList<TemporalRollbackFeature>> GetRollbackFeaturesAsync(
        TemporalGenerationWindow window,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateWindowCommand(GetRollbackFeaturesSql, connection, window);
        var features = new List<TemporalRollbackFeature>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            features.Add(new TemporalRollbackFeature
            {
                ObjectId = reader.GetInt64(0),
                ExistedAtCheckpoint = reader.GetBoolean(1),
                ExistsNow = reader.GetBoolean(2),
                Attributes = await ReadJsonAsync(reader, 3, cancellationToken).ConfigureAwait(false),
                Geometry = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetFieldValue<byte[]>(4),
                GeometryDiffers = reader.GetBoolean(5)
            });
        }

        return features;
    }

    private static NpgsqlCommand CreateWindowCommand(string sql, NpgsqlConnection connection, TemporalGenerationWindow window)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, window.StorageLayerId);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, window.FromGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, window.ToGeneration);
        return command;
    }

    public async Task<long?> ResolveCheckpointGenerationAsync(
        int storageLayerId,
        TemporalCheckpointKind kind,
        string value,
        long upperBoundGeneration,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        switch (kind)
        {
            case TemporalCheckpointKind.Timestamp:
                {
                    if (!DateTimeOffset.TryParse(
                            value,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                            out var timestamp))
                    {
                        return null;
                    }

                    await using var command = new NpgsqlCommand(ResolveTimestampCheckpointSql, connection);
                    command.Parameters.AddWithValue(NpgsqlDbType.Integer, storageLayerId);
                    command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, timestamp.ToUniversalTime());
                    command.Parameters.AddWithValue(NpgsqlDbType.Bigint, upperBoundGeneration);
                    var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    // No row at or before the timestamp resolves to generation 0 (start of history).
                    return result is long generation ? generation : 0L;
                }

            case TemporalCheckpointKind.Release:
            case TemporalCheckpointKind.Job:
            case TemporalCheckpointKind.EditSession:
            case TemporalCheckpointKind.Transaction:
                {
                    // These all resolve through the attribution source_id recorded alongside the change.
                    await using var command = new NpgsqlCommand(ResolveAttributionCheckpointSql, connection);
                    command.Parameters.AddWithValue(NpgsqlDbType.Integer, storageLayerId);
                    command.Parameters.AddWithValue(NpgsqlDbType.Text, value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Bigint, upperBoundGeneration);
                    var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    return result is long generation ? generation : (long?)null;
                }

            case TemporalCheckpointKind.Named:
                {
                    const string sql = """
                    SELECT generation
                    FROM honua.temporal_checkpoints
                    WHERE layer_id = $1 AND name = $2
                    """;
                    await using var command = new NpgsqlCommand(sql, connection);
                    command.Parameters.AddWithValue(NpgsqlDbType.Integer, storageLayerId);
                    command.Parameters.AddWithValue(NpgsqlDbType.Text, value);
                    var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    return result is long generation ? Math.Min(generation, upperBoundGeneration) : (long?)null;
                }

            default:
                return null;
        }
    }

    private static async Task<IReadOnlyList<TemporalChangeRecord>> ReadRecordsAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        var records = new List<TemporalChangeRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var generation = reader.GetInt64(0);
            var objectId = reader.GetInt64(1);
            var operation = (TemporalChangeKind)reader.GetInt16(2);
            var changedAt = reader.GetFieldValue<DateTimeOffset>(3);

            var actor = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(4);
            var source = await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false)
                ? TemporalAttributionSource.Unknown
                : (TemporalAttributionSource)reader.GetInt16(5);
            var operationName = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(6);
            var sourceId = await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(7);

            TemporalAttribution? attribution = null;
            if (actor is not null || source != TemporalAttributionSource.Unknown
                || operationName is not null || sourceId is not null)
            {
                attribution = new TemporalAttribution(actor, source, operationName, sourceId);
            }

            records.Add(new TemporalChangeRecord(
                Generation: generation,
                ObjectId: objectId,
                Operation: operation,
                ChangedAtUtc: changedAt.ToUniversalTime(),
                Attribution: attribution));
        }

        return records;
    }
}
