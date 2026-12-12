// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Partial: Layer + service extent recomputation.
//
// SQL helpers that read source-table geometry to derive a layer's catalog-SRID envelope,
// update honua.layers.extent for a single layer, recompute the union envelope on
// honua.services.service_extent, and load the schema/table/SRID metadata needed to refresh
// an extent. The mirror that propagates refreshed envelopes into the Metadata v2 graph
// (SyncRefreshedExtentsIntoV2GraphAsync) lives in the MetadataV2Graph partial because it
// touches IMetadataV2GraphStore. Extracted into its own file so extent-recomputation SQL
// stays in one place independent of the broader publish/persist flow.

using Honua.Core.Queries.Filters;
using Honua.Core.Features.Admin.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private static async Task<LayerExtentInsert?> ReadLayerExtentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        string table,
        string? geometryColumn,
        int sourceSrid,
        int? managedLayerId,
        CancellationToken cancellationToken,
        int targetSrid = CatalogExtentSrid)
    {
        if (string.IsNullOrWhiteSpace(geometryColumn))
        {
            return null;
        }

        var normalizedSourceSrid = sourceSrid > 0 ? sourceSrid : CatalogExtentSrid;

        // A managed-store layer shares the features table with every other managed layer;
        // its extent covers only its own rows.
        var layerPredicate = managedLayerId.HasValue
            ? $" AND {SqlIdentifier.QuoteIdentifier(ManagedLayerDiscriminatorColumn)} = @managedLayerId"
            : string.Empty;
        var sql = BuildLayerExtentSql(LayerExtentScan.Of(schema, table, geometryColumn) with { LayerPredicate = layerPredicate });

        await using var command = new NpgsqlCommand(sql, connection, transaction)
        {
            CommandTimeout = LayerExtentCommandTimeoutSeconds
        };
        command.Parameters.AddWithValue("@sourceSrid", normalizedSourceSrid);
        command.Parameters.AddWithValue("@targetSrid", targetSrid);
        if (managedLayerId.HasValue)
        {
            command.Parameters.AddWithValue("@managedLayerId", managedLayerId.Value);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0))
        {
            return null;
        }

        return new LayerExtentInsert(
            reader.GetDouble(0),
            reader.GetDouble(1),
            reader.GetDouble(2),
            reader.GetDouble(3),
            targetSrid);
    }

    internal sealed record LayerExtentScan(string QualifiedTable, string QuotedGeometryColumn)
    {
        public string LayerPredicate { get; init; } = string.Empty;

        public static LayerExtentScan Of(string schema, string table, string geometryColumn)
            => new(
                $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)}",
                SqlIdentifier.QuoteIdentifier(geometryColumn));
    }

    // Transforming every row's geometry costs time in proportion to its vertices, under the default
    // command timeout. The extent is taken in each stored SRID from the geometry bounding boxes, and
    // only that box's densified outline is transformed. A projection maps the outline to the boundary
    // of the box's image, so the image's extent is the outline's extent.
    // A box around a pole, such as one in a polar stereographic SRID, transforms to an outline that winds
    // once around it in longitude; that box reaches the pole and covers every longitude.
    internal static string BuildLayerExtentSql(LayerExtentScan scan)
        => $"""
            WITH source_boxes AS (
                SELECT
                    COALESCE(NULLIF(ST_SRID({scan.QuotedGeometryColumn}::geometry), 0), @sourceSrid) AS srid,
                    ST_Extent({scan.QuotedGeometryColumn}::geometry) AS box
                FROM {scan.QualifiedTable}
                WHERE {scan.QuotedGeometryColumn} IS NOT NULL{scan.LayerPredicate}
                GROUP BY 1
            ),
            target AS (
                SELECT EXISTS (
                    SELECT 1 FROM spatial_ref_sys
                    WHERE srid = @targetSrid AND proj4text LIKE '%+proj=longlat%') AS geographic
            ),
            {TransformedOutlinesSql},
            {CatalogBoxesSql}
            {ClampedExtentSql}
            """;

    // An extremum can fall between two outline samples. The outline is sampled at 256 and 512 segments
    // per side; the error shrinks with the square of the segment length, so the difference between the
    // two extents bounds the finer sampling's error and widens its extent.
    private const string TransformedOutlinesSql = """
        outline_samples AS (
            SELECT
                ST_Transform(ST_Segmentize(box_geom, side / 512.0), @targetSrid) AS fine,
                ST_Transform(ST_Segmentize(box_geom, side / 256.0), @targetSrid) AS coarse
            FROM (
                SELECT
                    ST_SetSRID(box::geometry, srid) AS box_geom,
                    GREATEST(ST_XMax(box) - ST_XMin(box), ST_YMax(box) - ST_YMin(box)) AS side
                FROM source_boxes
                WHERE box IS NOT NULL
                  AND srid <> @targetSrid
                  AND (ST_XMax(box) > ST_XMin(box) OR ST_YMax(box) > ST_YMin(box))
            ) AS boxes
        ),
        outlines AS (
            SELECT
                fine AS geom,
                ST_Expand(
                    ST_Envelope(fine),
                    GREATEST(abs(ST_XMin(fine) - ST_XMin(coarse)), abs(ST_XMax(fine) - ST_XMax(coarse))),
                    GREATEST(abs(ST_YMin(fine) - ST_YMin(coarse)), abs(ST_YMax(fine) - ST_YMax(coarse)))) AS bounds
            FROM outline_samples
        ),
        outline_windings AS (
            SELECT
                outline.geom,
                COALESCE((
                    SELECT sum(step - 360 * round(step / 360))
                    FROM (
                        SELECT ST_X(point.geom) - lag(ST_X(point.geom)) OVER (ORDER BY point.path) AS step
                        FROM ST_DumpPoints(ST_ExteriorRing(outline.geom)) AS point
                    ) AS steps
                ), 0) AS longitude_turn
            FROM outlines AS outline, target
            WHERE target.geographic
        )
        """;

    private const string CatalogBoxesSql = """
        catalog_boxes AS (
            SELECT ST_SetSRID(box::geometry, @targetSrid) AS geom
            FROM source_boxes
            WHERE box IS NOT NULL AND srid = @targetSrid
            UNION ALL
            SELECT ST_Transform(ST_SetSRID(box::geometry, srid), @targetSrid)
            FROM source_boxes
            WHERE box IS NOT NULL
              AND srid <> @targetSrid
              AND ST_XMax(box) = ST_XMin(box) AND ST_YMax(box) = ST_YMin(box)
            UNION ALL
            SELECT bounds FROM outlines
            UNION ALL
            SELECT CASE
                WHEN ST_YMax(geom) + ST_YMin(geom) > 0
                    THEN ST_MakeEnvelope(-180, ST_YMin(geom), 180, 90, @targetSrid)
                ELSE ST_MakeEnvelope(-180, -90, 180, ST_YMax(geom), @targetSrid)
            END
            FROM outline_windings
            WHERE abs(longitude_turn) > 180
        )
        """;

    private const string ClampedExtentSql = """
        SELECT
            CASE WHEN target.geographic AND extent IS NOT NULL THEN GREATEST(ST_XMin(extent), -180) ELSE ST_XMin(extent) END,
            CASE WHEN target.geographic AND extent IS NOT NULL THEN GREATEST(ST_YMin(extent), -90) ELSE ST_YMin(extent) END,
            CASE WHEN target.geographic AND extent IS NOT NULL THEN LEAST(ST_XMax(extent), 180) ELSE ST_XMax(extent) END,
            CASE WHEN target.geographic AND extent IS NOT NULL THEN LEAST(ST_YMax(extent), 90) ELSE ST_YMax(extent) END
        FROM (SELECT ST_Extent(geom) AS extent FROM catalog_boxes) AS extent_query, target;
        """;

    // The extent scan reads every row of the layer, so it is bounded like the snapshot copy rather than
    // by the driver's 30-second default.
    private const int LayerExtentCommandTimeoutSeconds = 300;

    // A layer whose source is not the one given is left as it is.
    private async Task<(LayerExtentRefreshLayerResult Public, LayerExtentInsert? Extent, LayerExtentRefreshMetadata Source, bool ExtentChanged)?> RefreshLayerExtentAsync(
        NpgsqlTransaction transaction,
        LayerSource source,
        int layerId,
        CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        var metadata = await GetLayerExtentRefreshMetadataAsync(
                connection,
                transaction,
                layerId,
                cancellationToken)
            .ConfigureAwait(false);
        if (metadata == null || !source.Holds(metadata.SourceConnectionId))
        {
            return null;
        }

        var extent = await ReadLayerExtentAsync(
                source.Connection,
                source.Transaction,
                metadata.Schema,
                metadata.Table,
                metadata.GeometryColumn,
                metadata.SourceSrid,
                metadata.IsManagedStore ? metadata.LayerId : null,
                cancellationToken)
            .ConfigureAwait(false);

        var sql = $"""
            WITH refreshed AS (
                SELECT CASE
                    WHEN @extentMinX IS NULL THEN NULL
                    ELSE ST_MakeEnvelope(@extentMinX, @extentMinY, @extentMaxX, @extentMaxY, @extentSrid)
                END AS extent
            )
            UPDATE {LayersTable} AS layer
            SET extent = refreshed.extent
            FROM refreshed
            WHERE layer.layer_id = @layerId
              AND layer.extent IS DISTINCT FROM refreshed.extent;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        AddNullableDouble(command, "@extentMinX", extent?.MinX);
        AddNullableDouble(command, "@extentMinY", extent?.MinY);
        AddNullableDouble(command, "@extentMaxX", extent?.MaxX);
        AddNullableDouble(command, "@extentMaxY", extent?.MaxY);
        command.Parameters.AddWithValue("@extentSrid", extent?.Srid ?? CatalogExtentSrid);
        var extentChanged = await command.ExecuteNonQueryAsync(cancellationToken) > 0;

        var publicResult = new LayerExtentRefreshLayerResult
        {
            StorageLayerId = metadata.LayerId,
            LayerName = metadata.LayerName,
            HasExtent = extent != null,
            ExtentSrid = extent?.Srid
        };
        // Legacy layer/service caches use WGS84; the canonical resource bbox must use
        // the resource's published CRS. Read the source boxes again rather than transforming
        // the WGS84 rectangle, which can lose extrema for nonlinear projections.
        var resourceExtent = metadata.PublishedSrid == CatalogExtentSrid
            ? extent
            : await ReadLayerExtentAsync(
                source.Connection,
                source.Transaction,
                metadata.Schema,
                metadata.Table,
                metadata.GeometryColumn,
                metadata.SourceSrid,
                metadata.IsManagedStore ? metadata.LayerId : null,
                cancellationToken,
                metadata.PublishedSrid).ConfigureAwait(false);
        return (publicResult, resourceExtent, metadata, extentChanged);
    }

    private async Task<bool> UpdateServiceExtentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            WITH extent_box AS (
                SELECT ST_Extent(l.extent) AS box
                FROM {ServiceLayersTable} sl
                INNER JOIN {LayersTable} l
                    ON l.layer_id = sl.layer_id
                WHERE sl.service_name = @serviceName
                  AND l.enabled = TRUE
                  AND l.extent IS NOT NULL
            ),
            computed_extent AS (
                SELECT
                    CASE
                        WHEN box IS NULL THEN NULL
                        ELSE ST_MakeEnvelope(
                            ST_XMin(box),
                            ST_YMin(box),
                            ST_XMax(box),
                            ST_YMax(box),
                            @catalogSrid)
                    END AS extent
                FROM extent_box
            )
            UPDATE {ServicesTable} AS service
            SET service_extent = computed_extent.extent,
                updated_at = NOW()
            FROM computed_extent
            WHERE service.service_name = @serviceName
              AND service.service_extent IS DISTINCT FROM computed_extent.extent;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@serviceName", serviceName);
        command.Parameters.AddWithValue("@catalogSrid", CatalogExtentSrid);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private async Task<LayerExtentRefreshMetadata?> GetLayerExtentRefreshMetadataAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int layerId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT
                layer_id,
                layer_name,
                table_schema,
                table_name,
                geometry_column,
                COALESCE(NULLIF(storage_srid, 0), NULLIF(srid, 0), @catalogSrid) AS source_srid,
                COALESCE(storage_options ->> 'managedStore', 'false') = 'true' AS managed_store,
                COALESCE(NULLIF(srid, 0), @catalogSrid) AS published_srid,
                source_connection_id
            FROM {LayersTable}
            WHERE layer_id = @layerId
            FOR UPDATE;
            """;

        // Locking the catalog row before the scan keeps a slower refresh from writing an older extent
        // over one computed from later data.
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        command.Parameters.AddWithValue("@catalogSrid", CatalogExtentSrid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (reader.IsDBNull(4))
        {
            return null;
        }

        return new LayerExtentRefreshMetadata(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetBoolean(6),
            reader.GetInt32(7))
        {
            SourceConnectionId = reader.IsDBNull(8) ? null : reader.GetGuid(8)
        };
    }
}
