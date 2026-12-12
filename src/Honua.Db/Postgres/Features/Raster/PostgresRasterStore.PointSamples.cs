// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore : ISingleRasterPointSampler
{
    // A source fitting one native block can skip the per-point extent lookup.
    private const int MaxDirectSampleDimension = 256;

    public async Task<RasterPointSamples?> TrySampleSingleRasterAsync(
        int layerId, RasterSampleCoordinates points, CancellationToken cancellationToken = default)
    {
        if (points.X.Length != points.Y.Length)
        {
            throw new ArgumentException("Sample coordinate arrays must have equal lengths.", nameof(points));
        }

        if (points.Srid <= 0 || points.X.Length == 0)
        {
            return null;
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SingleRasterPointSamplesSql;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@srid", points.Srid);
        AddParameter(command, "@maxDimension", MaxDirectSampleDimension);
        AddParameter(command, "@xs", points.X);
        AddParameter(command, "@ys", points.Y);
        return await ReadUnlessRasterStorageMissingAsync(connection,
            () => ReadPointSamplesAsync(command, points.X.Length, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    // A null key is outside coverage (the caller may try COG). An empty key is a gap inside
    // the raster and must still return the source's band count, with null values.
    // Generate the band list once. A per-point generate_series can make PostgreSQL estimate
    // 1,000 bands per sample and trigger JIT compilation even for small batches.
    private string SingleRasterPointSamplesSql
        => $"""
            WITH layer_ids AS (
                SELECT id FROM {_rasterDataTable} WHERE layer_id = @layerId LIMIT 2
            ), native_raster AS MATERIALIZED (
                SELECT r.id, r.convex_hull AS footprint, abs(r.scale_x) AS resolution,
                       ARRAY(SELECT generate_series(1, r.band_count)) AS bands,
                       r.upper_left_x, r.upper_left_y, r.scale_x, r.scale_y, r.skew_x, r.skew_y,
                       CASE WHEN r.width <= @maxDimension AND r.height <= @maxDimension
                            THEN {_blocks.NativeBlockIds("r")} END AS direct_ids
                FROM {_rasterDataTable} r
                WHERE r.layer_id = @layerId AND r.id = (SELECT min(id) FROM layer_ids HAVING count(*) = 1)
                  AND r.srid = @srid
                  AND r.width > 0 AND r.height > 0 AND r.band_count > 0
                  AND r.convex_hull IS NOT NULL AND r.scale_x IS NOT NULL AND r.scale_y IS NOT NULL
                  AND (cardinality(@xs) > 1 OR (r.width <= @maxDimension AND r.height <= @maxDimension))
            )
            SELECT p.ordinal, r.id, r.resolution,
                   CASE WHEN g.block_ids IS NOT NULL THEN ARRAY(
                       SELECT ST_Value(src.pixels, band, p.geom)
                       FROM unnest(r.bands) band ORDER BY band
                   ) END AS band_values
            FROM native_raster r
            CROSS JOIN LATERAL (
                SELECT CASE WHEN ST_Intersects(r.footprint, point.geom)
                            THEN COALESCE(r.direct_ids, {_blocks.NativeBlockIds("r", "point.geom")}) END AS block_ids,
                       array_agg(a.ordinal ORDER BY a.ordinal) AS ordinals, array_agg(point.geom ORDER BY a.ordinal) AS geoms
                FROM unnest(@xs, @ys) WITH ORDINALITY AS a(x, y, ordinal)
                CROSS JOIN LATERAL (SELECT ST_SetSRID(ST_MakePoint(a.x, a.y), @srid) AS geom) point
                GROUP BY block_ids
            ) g
            CROSS JOIN LATERAL ({_blocks.SampleBlocks("g.block_ids")}) src
            CROSS JOIN LATERAL unnest(g.ordinals, g.geoms) AS p(ordinal, geom)
            """;

    private static async Task<RasterPointSamples?> ReadPointSamplesAsync(
        DbCommand command, int count, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var samples = new Dictionary<int, object?>?[count];
        var rasterId = reader.GetInt64(1);
        var resolution = reader.GetDouble(2);
        do
        {
            if (!reader.IsDBNull(3))
            {
                var values = reader.GetFieldValue<double?[]>(3);
                var bands = new Dictionary<int, object?>(values.Length);
                for (var i = 0; i < values.Length; i++)
                {
                    bands.Add(i + 1, values[i]);
                }

                samples[checked((int)reader.GetInt64(0)) - 1] = bands;
            }
        }
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));

        return new RasterPointSamples(rasterId, resolution > 0 ? resolution : null, samples);
    }
}
