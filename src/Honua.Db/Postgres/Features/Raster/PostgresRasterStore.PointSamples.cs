// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore : ISingleRasterPointSampler
{
    // The batch reads the source raster directly. Larger sources use the ordinary point lookup.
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

    private string SingleRasterPointSamplesSql
        => $"""
            WITH layer_ids AS (
                SELECT id FROM {_rasterDataTable} WHERE layer_id = @layerId LIMIT 2
            ), native_raster AS MATERIALIZED (
                SELECT r.id, r.raster, ST_ConvexHull(r.raster) AS footprint, abs(ST_ScaleX(r.raster)) AS resolution
                FROM {_rasterDataTable} r
                WHERE r.layer_id = @layerId AND r.id = (SELECT min(id) FROM layer_ids HAVING count(*) = 1)
                  AND r.srid = @srid
                  AND r.width <= @maxDimension AND r.height <= @maxDimension
            )
            SELECT p.ordinal, r.id, r.resolution,
                   CASE WHEN ST_Intersects(r.footprint, point.geom) THEN ARRAY(
                       SELECT ST_Value(r.raster, band, point.geom)
                       FROM generate_series(1, ST_NumBands(r.raster)) band ORDER BY band
                   ) END AS band_values
            FROM native_raster r
            CROSS JOIN unnest(@xs, @ys) WITH ORDINALITY AS p(x, y, ordinal)
            CROSS JOIN LATERAL (SELECT ST_SetSRID(ST_MakePoint(p.x, p.y), @srid) AS geom) point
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
