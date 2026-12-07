// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Features.Raster;

internal readonly record struct NativeBlockWindow
{
    public required double West { get; init; }

    public required double South { get; init; }

    public required double East { get; init; }

    public required double North { get; init; }

    public required int Columns { get; init; }

    public required int Rows { get; init; }

    public required int Srid { get; init; }

    public double CellWidth => (East - West) / Columns;

    public double CellHeight => (North - South) / Rows;
}

internal readonly record struct NativeBlockExport(int LayerId, long RasterId, NativeBlockWindow Window);

// Serves a nearest-neighbour framed TIFF by sampling stored native blocks in process, so PostGIS
// neither unions, clips, warps nor encodes them. Every decline returns null and the caller runs
// the general SQL export.
internal sealed class RasterNativeBlockWindow
{
    private const int MaximumCells = 4_194_304;

    private readonly string _sql;

    public RasterNativeBlockWindow(string rasterDataTable, string blocksTable)
    {
        _sql = $"""
            WITH source AS MATERIALIZED (
                SELECT rd.id, grid.upperleftx, grid.upperlefty, grid.scalex, grid.scaley, grid.srid
                FROM {rasterDataTable} rd
                CROSS JOIN LATERAL ST_MetaData(rd.raster) AS grid
                WHERE rd.layer_id = @layerId AND rd.id = @rasterId
                  AND grid.srid = @srid AND grid.numbands = 1
                  AND grid.skewx = 0 AND grid.skewy = 0 AND grid.scalex > 0 AND grid.scaley < 0
                  AND ((@east - @west) / grid.scalex) * ((@north - @south) / -grid.scaley) <= {MaximumCells}
            )
            SELECT s.upperleftx, s.upperlefty, s.scalex, s.scaley, crs.auth_srid, crs.projected,
                   b.band_nodata, ST_AsBinary(b.rast)
            FROM source s
            JOIN LATERAL (
                SELECT r.auth_srid, r.srtext LIKE 'PROJCS%' AS projected
                FROM spatial_ref_sys r
                WHERE r.srid = s.srid AND r.auth_name = 'EPSG' AND r.auth_srid BETWEEN 1 AND 65535
                  AND (r.srtext LIKE 'PROJCS%' OR r.srtext LIKE 'GEOGCS%')
            ) AS crs ON TRUE
            JOIN {blocksTable} b ON b.raster_data_id = s.id AND b.overview_factor = 1
                AND b.extent && ST_MakeEnvelope(@west, @south, @east, @north)
            ORDER BY b.id
            """;
    }

    // The request shape whose framed output is nearest-neighbour native cells in the clip CRS.
    internal static bool IsNativeFramedTiff(RasterQuery query)
        => query.ClipRegion is { Inverted: false, Srid: > 0 } clip
            && (query.OutputSrid is null || query.OutputSrid == clip.Srid)
            && query is
            {
                CoverClipExtent: true, OutputFormat: RasterFormat.TIFF, OutputWidth: > 0, OutputHeight: > 0,
                ResamplingAlgorithm: ResamplingAlgorithm.NearestNeighbor, RenderingClip: null,
                Bands: null or { Length: 0 }, BandArithmetic: null, Terrain: null, Stretch: null, Colormap: null
            };

    internal static NativeBlockWindow? Plan(RasterQuery query)
    {
        if (!IsNativeFramedTiff(query) || query.TiffCompression is not (null or TiffCompression.None))
        {
            return null;
        }

        var columns = query.OutputWidth!.Value;
        var rows = query.OutputHeight!.Value;
        if ((long)columns * rows > MaximumCells)
        {
            return null;
        }

        try
        {
            var clip = FilterParserGeometryGuard.ParseWkbGeometry(query.ClipRegion!.Value.Geometry, "Raster clip region");
            var box = clip.EnvelopeInternal;
            if (!clip.IsRectangle || box.Width <= 0 || box.Height <= 0)
            {
                return null;
            }

            return new NativeBlockWindow
            {
                West = box.MinX,
                South = box.MinY,
                East = box.MaxX,
                North = box.MaxY,
                Columns = columns,
                Rows = rows,
                Srid = query.ClipRegion.Value.Srid!.Value,
            };
        }
        catch (Exception ex) when (ex is ParseException or ArgumentException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    public async Task<RasterResult?> TryExportAsync(
        DbConnection connection, NativeBlockExport export, CancellationToken cancellationToken)
    {
        var window = export.Window;
        await using var command = connection.CreateCommand();
        command.CommandText = _sql;
        command.AddParameter("@layerId", export.LayerId);
        command.AddParameter("@rasterId", export.RasterId);
        command.AddParameter("@srid", window.Srid);
        command.AddParameter("@west", window.West);
        command.AddParameter("@south", window.South);
        command.AddParameter("@east", window.East);
        command.AddParameter("@north", window.North);

        RasterBlockCanvas? canvas = null;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            canvas ??= RasterBlockCanvas.TryCreate(reader, window);
            var noData = reader.GetFieldValue<double?[]>(6);
            if (canvas is null || !canvas.TryPlace(reader.GetFieldValue<byte[]>(7), noData))
            {
                return null;
            }
        }

        return canvas?.ToResult();
    }
}
