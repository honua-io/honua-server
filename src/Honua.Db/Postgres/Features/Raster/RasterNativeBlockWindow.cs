// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Data.Common;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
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

    public required RasterFormat Format { get; init; }

    public double CellWidth => (East - West) / Columns;

    public double CellHeight => (North - South) / Rows;
}

internal readonly record struct NativeBlockExport(int LayerId, long RasterId, NativeBlockWindow Window);

// Sample stored blocks in process for simple framed exports. A decline runs the general SQL export.
internal sealed class RasterNativeBlockWindow
{
    internal const int MaximumCells = 4_194_304;

    // The pool bucket that fits a 256x256 block of four-byte samples plus its WKB header.
    private const int MaximumBlockBytes = 512 * 1024;

    private readonly string _tiffSql;
    private readonly string _pngSql;
    private readonly string _projectedPngSql;

    public RasterNativeBlockWindow(string rasterDataTable, string blocksTable, string statisticsTable)
    {
        _tiffSql = BuildSql(rasterDataTable, blocksTable, (null, false));
        _pngSql = BuildSql(rasterDataTable, blocksTable, (statisticsTable, false));
        _projectedPngSql = BuildSql(rasterDataTable, blocksTable, (statisticsTable, true));
    }

    private static string BuildSql(
        string rasterDataTable, string blocksTable, (string? StatisticsTable, bool Projected) png)
    {
        var statisticsTable = png.StatisticsTable;
        const string box = "ST_MakeEnvelope(s.west, s.south, s.east, s.north)";
        // Bilinear interpolation may need a sample across a block edge, outside the frame.
        var search = statisticsTable is null ? box : $"ST_Expand({box}, s.scalex, -s.scaley)";
        var range = statisticsTable is null ? string.Empty : ", stats.min_value, stats.max_value, s.srid <> @srid, s.pixel_type";
        var statistics = statisticsTable is null ? string.Empty
            : $"LEFT JOIN {statisticsTable} stats ON stats.raster_data_id = s.id AND stats.band_number = 1";
        // A missing statistics row requires a one-time backfill. Signal it without sending
        // block pixels twice. A stored row with NULL extrema is an all-NoData source.
        var pixels = statisticsTable is null ? "ST_AsBinary(b.rast)"
            : "CASE WHEN stats.raster_data_id IS NOT NULL THEN ST_AsBinary(b.rast) END";
        return $"""
            {BuildSourceSql(rasterDataTable, png)}
            SELECT s.upperleftx, s.upperlefty, s.scalex, s.scaley, crs.auth_srid, crs.projected,
                   b.band_nodata, {pixels}{range}
            FROM source s
            {statistics}
            JOIN LATERAL (
                SELECT r.auth_srid, r.srtext LIKE 'PROJCS%' AS projected
                FROM spatial_ref_sys r
                WHERE r.srid = s.srid AND r.auth_name = 'EPSG' AND r.auth_srid BETWEEN 1 AND 65535
                  AND (r.srtext LIKE 'PROJCS%' OR r.srtext LIKE 'GEOGCS%')
            ) AS crs ON TRUE
            JOIN {blocksTable} b ON b.raster_data_id = s.id AND b.overview_factor = 1
                AND b.extent && {search}
            ORDER BY b.id
            """;
    }

    private static string BuildSourceSql(string rasterDataTable, (string? StatisticsTable, bool Projected) png)
    {
        var (statisticsTable, projected) = png;
        // Select the matching envelope by source SRID in the same round trip as the block fetch.
        var alternate = projected ? ", (4326, @westLon, @southLat, @eastLon, @northLat)" : string.Empty;
        // A 2x2 kernel can miss entire rows or columns beyond 2x reduction. Let GDAL
        // widen its filter there. Allow for coordinate roundoff at an exact 2x step.
        var rowHeight = projected ? "(CASE WHEN a.srid = 4326 THEN @maxRowDegrees ELSE @cellHeight END)" : "@cellHeight";
        var scale = statisticsTable is null ? string.Empty
            : $"AND a.east - a.west <= rd.scale_x * @columns * 2.000000001 AND {rowHeight} <= -rd.scale_y * 2.000000001";
        return $"""
            WITH source AS MATERIALIZED (
                SELECT rd.id, rd.upper_left_x AS upperleftx, rd.upper_left_y AS upperlefty,
                       rd.scale_x AS scalex, rd.scale_y AS scaley, rd.srid, rd.pixel_type, a.west, a.south, a.east, a.north
                FROM {rasterDataTable} rd
                JOIN (VALUES (@srid, @west, @south, @east, @north){alternate}) a(srid, west, south, east, north)
                    ON a.srid = rd.srid
                WHERE rd.layer_id = @layerId AND rd.id = @rasterId
                  AND rd.band_count = 1
                  AND rd.skew_x = 0 AND rd.skew_y = 0 AND rd.scale_x > 0 AND rd.scale_y < 0
                  {scale}
                  AND ((a.east - a.west) / rd.scale_x) * ((a.north - a.south) / -rd.scale_y) <= {MaximumCells}
            )
            """;
    }

    // The request shape whose framed output is nearest-neighbour native cells in the clip CRS.
    internal static bool IsNativeFramedTiff(RasterQuery query)
        => query.OutputFormat == RasterFormat.TIFF && query.ResamplingAlgorithm == ResamplingAlgorithm.NearestNeighbor
            && IsSimpleFrame(query);

    private static bool IsSimpleFrame(RasterQuery query)
        => query.ClipRegion is { Inverted: false, Srid: > 0 } clip
            && (query.OutputSrid is null || query.OutputSrid == clip.Srid)
            && query is
            {
                CoverClipExtent: true, OutputWidth: > 0, OutputHeight: > 0, RenderingClip: null,
                Bands: null or { Length: 0 }, BandArithmetic: null, Terrain: null, Stretch: null, Colormap: null
            };

    internal static NativeBlockWindow? Plan(RasterQuery query)
    {
        var png = query is { OutputFormat: RasterFormat.PNG, ResamplingAlgorithm: ResamplingAlgorithm.Bilinear, PixelSize: null }
            && IsSimpleFrame(query);
        if (!png && (!IsNativeFramedTiff(query) || query.TiffCompression is not (null or TiffCompression.None)))
        {
            return null;
        }

        var columns = query.OutputWidth!.Value;
        var rows = query.OutputHeight!.Value;
        if ((long)columns * rows > MaximumCells || (png && Math.Max(columns, rows) > ushort.MaxValue))
        {
            return null;
        }

        return ParseWindow(query, columns, rows);
    }

    private static NativeBlockWindow? ParseWindow(RasterQuery query, int columns, int rows)
    {
        try
        {
            var clip = FilterParserGeometryGuard.ParseWkbGeometry(query.ClipRegion!.Value.Geometry, "Raster clip region");
            var box = clip.EnvelopeInternal;
            if (!clip.IsRectangle || box.Width <= 0 || box.Height <= 0
                || !double.IsFinite(box.Width) || !double.IsFinite(box.Height))
            {
                return null;
            }

            return new NativeBlockWindow
            {
                Format = query.OutputFormat,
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

    private string BindBlockQuery(DbCommand command, NativeBlockWindow window)
    {
        if (window.Format != RasterFormat.PNG)
        {
            return _tiffSql;
        }

        command.AddParameter("@columns", window.Columns);
        command.AddParameter("@cellHeight", window.CellHeight);
        const double limit = SpatialConstants.WebMercatorExtent;
        if (window.Srid != 3857 || window.West < -limit || window.South < -limit || window.East > limit || window.North > limit)
        {
            return _pngSql;
        }

        var (west, south) = WebMercatorMath.WebMercatorToLonLat(window.West, window.South);
        var (east, north) = WebMercatorMath.WebMercatorToLonLat(window.East, window.North);
        command.AddParameter("@westLon", west);
        command.AddParameter("@southLat", south);
        command.AddParameter("@eastLon", east);
        command.AddParameter("@northLat", north);
        command.AddParameter("@maxRowDegrees", MaximumLatitudeStep(window));
        return _projectedPngSql;
    }

    // Inverse Mercator has its largest latitude span in the row nearest the equator.
    private static double MaximumLatitudeStep(NativeBlockWindow window)
    {
        var row = Math.Clamp(Math.Floor(window.North / window.CellHeight), 0, window.Rows - 1);
        var north = window.North - row * window.CellHeight;
        return WebMercatorMath.WebMercatorToLonLat(0, north).Lat
            - WebMercatorMath.WebMercatorToLonLat(0, north - window.CellHeight).Lat;
    }

    public async Task<(RasterBlockCanvas? Canvas, bool NeedsStatistics)> TryReadCanvasAsync(
        DbConnection connection, NativeBlockExport export, CancellationToken cancellationToken)
    {
        var window = export.Window;
        await using var command = connection.CreateCommand();
        command.CommandText = BindBlockQuery(command, window);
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
            if (window.Format == RasterFormat.PNG && reader.IsDBNull(7))
            {
                return (null, reader.GetFieldValue<double?[]>(6) is [{ }]);
            }

            canvas ??= RasterBlockCanvas.TryCreate(reader, window);
            if (canvas is null || !TryPlaceBlock(reader, canvas, ArrayPool<byte>.Shared))
            {
                return default;
            }
        }

        return (canvas, false);
    }

    internal static bool TryPlaceBlock(DbDataReader reader, RasterBlockCanvas canvas, ArrayPool<byte> pool)
    {
        const int blockOrdinal = 7;
        var noData = reader.GetFieldValue<double?[]>(6);
        var length = reader.GetBytes(blockOrdinal, 0, null, 0, 0);
        if (length is <= 0 or > MaximumBlockBytes)
        {
            return false;
        }

        var byteCount = (int)length;
        var buffer = pool.Rent(byteCount);
        try
        {
            return reader.GetBytes(blockOrdinal, 0, buffer, 0, byteCount) == byteCount
                && canvas.TryPlace(buffer.AsSpan(0, byteCount), noData);
        }
        finally
        {
            pool.Return(buffer);
        }
    }
}
