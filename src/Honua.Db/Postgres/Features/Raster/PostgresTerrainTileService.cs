// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Data.Common;
using System.IO.Compression;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresTerrainTileService : ITerrainTileService
{
    private static readonly FrozenSet<string> NumericPixelTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "1BB",
        "2BUI",
        "4BUI",
        "8BSI",
        "8BUI",
        "16BSI",
        "16BUI",
        "32BSI",
        "32BUI",
        "32BF",
        "64BF"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static readonly byte[] EmptyTerrainRgbPng = PngEncoder.EncodeRgba(
        new byte[TerrainRgbEncoding.TileSize * TerrainRgbEncoding.TileSize * 4],
        TerrainRgbEncoding.TileSize,
        TerrainRgbEncoding.TileSize);

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ICrsRegistry _crsRegistry;
    private readonly IRasterStore _rasterStore;
    private readonly ILogger<PostgresTerrainTileService> _logger;
    private readonly string _rasterDataTable;
    private readonly RasterBlockSql _blocks;

    public PostgresTerrainTileService(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ICrsRegistry crsRegistry,
        IRasterStore rasterStore,
        ILogger<PostgresTerrainTileService> logger,
        string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _crsRegistry = crsRegistry ?? throw new ArgumentNullException(nameof(crsRegistry));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _rasterDataTable = SchemaSearchPath.QualifyTable("raster_data", schemaName);
        _blocks = new RasterBlockSql(schemaName);
    }

    public async Task<TerrainDatasetMetadata?> GetDatasetMetadataAsync(
        int layerId,
        RasterMergeStrategy mergeStrategy,
        CancellationToken cancellationToken = default)
    {
        var rasters = await _rasterStore.ListRastersAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (rasters.Length == 0)
        {
            return null;
        }

        var candidateSourceSrid = ResolveSourceSrid(rasters);
        var sourceSrid = await ResolveSupportedSourceSridAsync(candidateSourceSrid, cancellationToken).ConfigureAwait(false);
        var unsupportedReasons = GetUnsupportedReasons(rasters, candidateSourceSrid, sourceSrid);
        var bandCount = RasterMetadataHelpers.ResolveSingleValue(rasters.Select(static raster => (int?)raster.BandCount));
        var pixelType = RasterMetadataHelpers.ResolveSingleString(rasters.Select(static raster => raster.PixelType));
        var noDataValue = RasterMetadataHelpers.ResolveSingleValue(rasters.Select(static raster => raster.NoDataValue));
        var sourceExtent = sourceSrid.HasValue ? ComputeAggregateExtent(rasters, sourceSrid.Value) : null;
        var wgs84Bounds = sourceSrid.HasValue
            ? await GetWgs84BoundsAsync(layerId, cancellationToken).ConfigureAwait(false)
            : null;

        var metadata = new TerrainDatasetMetadata
        {
            LayerId = layerId,
            RasterIds = [.. rasters.Select(static raster => raster.Id)],
            RasterCount = rasters.Length,
            SourceSrid = sourceSrid,
            SourceExtent = sourceExtent,
            Wgs84Bounds = wgs84Bounds,
            PixelType = pixelType,
            BandCount = bandCount,
            SourceNoDataValue = noDataValue,
            VerticalUnit = null,
            VerticalDatum = null,
            IsSupported = unsupportedReasons.Length == 0,
            UnsupportedReasons = unsupportedReasons
        };

        PostgresTerrainLog.TerrainMetadataResolved(_logger, layerId, rasters.Length, metadata.IsSupported);
        return metadata;
    }

    public async Task<TerrainTileResult> GetTerrainRgbTileAsync(
        TerrainTileRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.TileSize != TerrainRgbEncoding.TileSize)
        {
            throw new TerrainTileException(
                TerrainTileFailureKind.UnsupportedSource,
                $"Terrain-RGB tiles must be {TerrainRgbEncoding.TileSize}x{TerrainRgbEncoding.TileSize} pixels.");
        }

        await ValidateSupportedMetadataAsync(
            request.LayerId,
            request.MergeStrategy,
            cancellationToken).ConfigureAwait(false);

        var rasterIds = await GetIntersectingRasterIdsAsync(
            request.LayerId,
            request.Z,
            request.X,
            request.Y,
            cancellationToken).ConfigureAwait(false);

        return rasterIds.Length == 0
            ? CreateEmptyTerrainTileResult(request)
            : await RenderTerrainRgbTileAsync(request, rasterIds, cancellationToken).ConfigureAwait(false);
    }

    private TerrainTileResult CreateEmptyTerrainTileResult(TerrainTileRequest request)
    {
        PostgresTerrainLog.TerrainTileGenerated(
            _logger,
            request.LayerId,
            request.Z,
            request.X,
            request.Y,
            rasterCount: 0,
            EmptyTerrainRgbPng.Length,
            allNoData: true);
        return new TerrainTileResult
        {
            Data = EmptyTerrainRgbPng,
            SelectedRasterCount = 0,
            IsAllNoData = true
        };
    }

    private async Task<TerrainTileResult> RenderTerrainRgbTileAsync(
        TerrainTileRequest request,
        long[] rasterIds,
        CancellationToken cancellationToken)
    {
        var rgbaLength = TerrainRgbEncoding.TileSize * TerrainRgbEncoding.TileSize * 4;
        var rgba = ArrayPool<byte>.Shared.Rent(rgbaLength);
        try
        {
            rgba.AsSpan(0, rgbaLength).Clear();
            var hasData = await PopulateTerrainRgbAsync(request, rasterIds, rgba, cancellationToken).ConfigureAwait(false);
            var png = hasData
                ? PngEncoder.EncodeRgba(rgba.AsSpan(0, rgbaLength), TerrainRgbEncoding.TileSize, TerrainRgbEncoding.TileSize)
                : EmptyTerrainRgbPng;
            PostgresTerrainLog.TerrainTileGenerated(
                _logger, request.LayerId, request.Z, request.X, request.Y, rasterIds.Length, png.Length, allNoData: !hasData);
            return new TerrainTileResult { Data = png, SelectedRasterCount = rasterIds.Length, IsAllNoData = !hasData };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rgba);
        }
    }

    private async Task<long[]> GetIntersectingRasterIdsAsync(
        int layerId,
        int z,
        int x,
        int y,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH tile_bounds AS (
                SELECT ST_TileEnvelope(@z, @x, @y) AS geom
            )
            SELECT id
            FROM {_rasterDataTable}, tile_bounds tb
            WHERE layer_id = @layerId
              AND srid > 0
              AND ST_Intersects(
                  CASE
                      WHEN srid = 3857 THEN convex_hull
                      ELSE ST_Transform(convex_hull, 3857)
                  END,
                  tb.geom)
            ORDER BY COALESCE(acquisition_date, created_at) DESC, created_at DESC, id DESC
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@z", z);
        AddParameter(command, "@x", x);
        AddParameter(command, "@y", y);

        var rasterIds = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rasterIds.Add(reader.GetInt64(0));
        }

        return [.. rasterIds];
    }

    // RasterPoint places point p in the CRS of raster r; NULL skips the point.
    private readonly record struct SampleGrid(string PointsCte, string[] KeyColumns, string RasterPoint)
    {
        public string? HullEnvelopeExpression { get; init; }
    }

    // Samples band 1 of every requested raster at the grid points it covers. Each raster reads only
    // the native blocks around its own reprojected sample points, so no sampled pixel is missed.
    private string SampleCtes(SampleGrid grid)
        => $"""
            {CoveredPointCtes(grid)},
            {WindowedSampleCtes(grid)}
            """;

    private static string SampleKeys(SampleGrid grid, string alias)
        => string.Join(", ", grid.KeyColumns.Select(key => $"{alias}.{key}"));

    // The requested rasters, and each grid point placed in every raster whose hull covers it.
    private string CoveredPointCtes(SampleGrid grid)
    {
        var hullEnvelopeSelect = grid.HullEnvelopeExpression is { } expr
            ? $",\n                       {expr} AS hull_env"
            : string.Empty;
        var hullEnvelopeColumn = grid.HullEnvelopeExpression is not null ? ", r.hull_env" : string.Empty;
        return $"""
            sources AS MATERIALIZED (
                SELECT r.id,
                       r.created_at,
                       COALESCE(r.acquisition_date, r.created_at) AS effective_acquisition,
                       r.srid,
                       r.scale_x,
                       r.scale_y,
                       r.skew_x,
                       r.skew_y,
                       r.convex_hull AS hull{hullEnvelopeSelect}
                FROM {_rasterDataTable} r
                WHERE r.layer_id = @layerId
                  AND r.id = ANY(@rasterIds)
            ),
            covered AS MATERIALIZED (
                SELECT {SampleKeys(grid, "sampled")}, sampled.id, sampled.geom
                FROM (
                    SELECT {SampleKeys(grid, "p")}, r.id, r.hull{hullEnvelopeColumn}, {grid.RasterPoint} AS geom
                    FROM {grid.PointsCte} p
                    JOIN sources r ON TRUE
                ) AS sampled
                WHERE ST_Intersects(sampled.hull, sampled.geom)
            )
            """;
    }

    private string WindowedSampleCtes(SampleGrid grid)
        => $"""
            sample_bounds AS MATERIALIZED (
                SELECT c.id, ST_Envelope(ST_Collect(c.geom)) AS geom
                FROM covered c
                GROUP BY c.id
            ),
            windows AS MATERIALIZED (
                SELECT r.id,
                       r.created_at,
                       r.effective_acquisition,
                       {_blocks.NativeWindow("r", "sample_extent.geom")} AS pixels
                FROM sources r
                JOIN sample_bounds sample_extent ON sample_extent.id = r.id
            ),
            samples AS MATERIALIZED (
                SELECT {SampleKeys(grid, "c")},
                       w.id,
                       w.created_at,
                       w.effective_acquisition,
                       ST_Value(w.pixels, 1, c.geom, true) AS value
                FROM covered c
                JOIN windows w ON w.id = c.id
            )
            """;

    private async Task<bool> PopulateTerrainRgbAsync(
        TerrainTileRequest request,
        long[] rasterIds,
        byte[] rgba,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH tile_bounds AS (
                SELECT ST_TileEnvelope(@z, @x, @y) AS geom
            ),
            bounds AS (
                SELECT ST_XMin(geom) AS xmin,
                       ST_XMax(geom) AS xmax,
                       ST_YMin(geom) AS ymin,
                       ST_YMax(geom) AS ymax
                FROM tile_bounds
            ),
            pixels AS (
                SELECT px,
                       py,
                       ST_SetSRID(
                           ST_MakePoint(
                               xmin + ((px + 0.5) * ((xmax - xmin) / @tileSize)),
                               ymax - ((py + 0.5) * ((ymax - ymin) / @tileSize))
                           ),
                           3857
                       ) AS geom
                FROM bounds,
                     generate_series(0, @tileSize - 1) AS px,
                     generate_series(0, @tileSize - 1) AS py
            ),
            {SampleCtes(new SampleGrid(
                "pixels",
                ["px", "py"],
                "CASE WHEN r.srid = 3857 THEN p.geom WHEN ST_Intersects(r.hull_env, p.geom) THEN ST_Transform(p.geom, r.srid) ELSE NULL END")
                {
                    HullEnvelopeExpression = "CASE WHEN r.srid = 3857 THEN NULL ELSE ST_Envelope(ST_Transform(r.convex_hull, 3857)) END"
                })}
            SELECT p.px,
                   p.py,
                   CASE @mergeStrategy
                       WHEN 'Average' THEN AVG(s.value)
                       WHEN 'Max' THEN MAX(s.value)
                       WHEN 'Min' THEN MIN(s.value)
                       WHEN 'Oldest' THEN (ARRAY_AGG(s.value ORDER BY s.effective_acquisition ASC, s.created_at ASC, s.id ASC) FILTER (WHERE s.value IS NOT NULL))[1]
                       ELSE (ARRAY_AGG(s.value ORDER BY s.effective_acquisition DESC, s.created_at DESC, s.id DESC) FILTER (WHERE s.value IS NOT NULL))[1]
                   END AS elevation
            FROM pixels p
            LEFT JOIN samples s ON s.px = p.px AND s.py = p.py
            GROUP BY p.px, p.py
            ORDER BY p.py, p.px
            """;
        AddParameter(command, "@layerId", request.LayerId);
        AddParameter(command, "@z", request.Z);
        AddParameter(command, "@x", request.X);
        AddParameter(command, "@y", request.Y);
        AddParameter(command, "@tileSize", request.TileSize);
        AddParameter(command, "@rasterIds", rasterIds);
        AddParameter(command, "@mergeStrategy", request.MergeStrategy.ToString());

        var hasData = false;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var px = reader.GetInt32(0);
            var py = reader.GetInt32(1);
            var elevation = reader.IsDBNull(2) ? (double?)null : reader.GetDouble(2);
            var index = (py * request.TileSize + px) * 4;
            WriteTerrainPixel(rgba.AsSpan(index, 4), elevation);
            hasData |= elevation.HasValue && double.IsFinite(elevation.Value);
        }

        return hasData;
    }

    internal static void WriteTerrainPixel(Span<byte> destination, double? elevation)
    {
        var pixel = TerrainRgbEncoding.Encode(elevation);
        destination[0] = pixel.R;
        destination[1] = pixel.G;
        destination[2] = pixel.B;
        // RGB zero also represents the valid elevation -10000m. Retain its
        // opacity and distinguish missing samples using the PNG alpha channel.
        destination[3] = elevation.HasValue && double.IsFinite(elevation.Value) ? byte.MaxValue : (byte)0;
    }

    private async Task<double[]?> GetWgs84BoundsAsync(int layerId, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH source_extents AS (
                SELECT CASE
                           WHEN srid = 4326 THEN envelope
                           ELSE ST_Transform(envelope, 4326)
                       END AS geom
                FROM {_rasterDataTable}
                WHERE layer_id = @layerId
                  AND srid > 0
            ),
            extent AS (
                SELECT ST_Extent(geom) AS box
                FROM source_extents
            )
            SELECT ST_XMin(box) AS xmin,
                   ST_YMin(box) AS ymin,
                   ST_XMax(box) AS xmax,
                   ST_YMax(box) AS ymax
            FROM extent
            WHERE box IS NOT NULL
            """;
        AddParameter(command, "@layerId", layerId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return
        [
            reader.GetDouble(0),
            reader.GetDouble(1),
            reader.GetDouble(2),
            reader.GetDouble(3)
        ];
    }

    private async Task<int?> ResolveSupportedSourceSridAsync(int? sourceSrid, CancellationToken cancellationToken)
    {
        if (!sourceSrid.HasValue)
        {
            return null;
        }

        return await _crsRegistry.IsSridSupportedAsync(sourceSrid.Value, cancellationToken).ConfigureAwait(false)
            ? sourceSrid
            : null;
    }

    private static string[] GetUnsupportedReasons(RasterInfo[] rasters, int? candidateSourceSrid, int? sourceSrid)
    {
        var reasons = new List<string>();

        if (rasters.Any(static raster => !raster.Srid.HasValue || raster.Srid.Value <= 0))
        {
            reasons.Add("Source raster CRS is unavailable.");
        }

        if (rasters.Select(static raster => raster.Srid).Distinct().Count() > 1)
        {
            reasons.Add("Terrain-RGB v1 requires one source CRS per dataset.");
        }
        else if (candidateSourceSrid.HasValue && !sourceSrid.HasValue)
        {
            reasons.Add("Source raster CRS is not registered or supported.");
        }

        if (rasters.Any(static raster => raster.BandCount != 1))
        {
            reasons.Add("Terrain-RGB v1 requires a single numeric elevation band.");
        }

        if (rasters.Any(static raster => !NumericPixelTypes.Contains(raster.PixelType)))
        {
            reasons.Add("Terrain-RGB v1 requires a numeric source pixel type.");
        }

        return [.. reasons];
    }

    private static int? ResolveSourceSrid(RasterInfo[] rasters)
    {
        if (rasters.Any(static raster => raster.Srid is not > 0))
        {
            return null;
        }

        return RasterMetadataHelpers.ResolveSingleValue(rasters.Select(static raster => raster.Srid));
    }

    private static RasterExtent? ComputeAggregateExtent(RasterInfo[] rasters, int sourceSrid)
    {
        var hasExtent = false;
        var xMin = double.MaxValue;
        var yMin = double.MaxValue;
        var xMax = double.MinValue;
        var yMax = double.MinValue;

        foreach (var raster in rasters)
        {
            if (raster.Extent is not { } extent)
            {
                continue;
            }

            hasExtent = true;
            xMin = Math.Min(xMin, extent.XMin);
            yMin = Math.Min(yMin, extent.YMin);
            xMax = Math.Max(xMax, extent.XMax);
            yMax = Math.Max(yMax, extent.YMax);
        }

        if (!hasExtent)
        {
            return null;
        }

        return new RasterExtent
        {
            XMin = xMin,
            YMin = yMin,
            XMax = xMax,
            YMax = yMax,
            Srid = sourceSrid
        };
    }

    private static void AddParameter(DbCommand command, string name, object value)
        => command.AddParameter(name, value);

    internal static class PngEncoder
    {
        private static readonly uint[] CrcTable = CreateCrcTable();

        internal static byte[] EncodeRgba(byte[] rgba, int width, int height)
            => EncodeRgba(rgba.AsSpan(), width, height);

        internal static byte[] EncodeRgba(ReadOnlySpan<byte> rgba, int width, int height)
        {
            if (rgba.Length != checked(width * height * 4))
            {
                throw new ArgumentException("RGBA buffer length does not match image dimensions.", nameof(rgba));
            }

            using var png = new MemoryStream();
            png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
            WriteIhdrChunk(png, width, height);
            WriteIdatChunk(png, rgba, width * 4);
            WriteChunk(png, "IEND", ReadOnlySpan<byte>.Empty);
            return png.ToArray();
        }

        private static void WriteIhdrChunk(Stream png, int width, int height)
        {
            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
            BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
            ihdr[8] = 8; // bit depth
            ihdr[9] = 6; // truecolor with alpha
            ihdr[10] = 0; // compression
            ihdr[11] = 0; // filter
            ihdr[12] = 0; // interlace
            WriteChunk(png, "IHDR", ihdr);
        }

        private static void WriteIdatChunk(Stream png, ReadOnlySpan<byte> rgba, int stride)
        {
            var height = stride == 0 ? 0 : rgba.Length / stride;
            var rawLength = (stride + 1) * height;
            var raw = ArrayPool<byte>.Shared.Rent(rawLength);
            try
            {
                for (var row = 0; row < height; row++)
                {
                    var rawOffset = row * (stride + 1);
                    raw[rawOffset] = 0;
                    rgba.Slice(row * stride, stride).CopyTo(raw.AsSpan(rawOffset + 1, stride));
                }

                using var compressed = new MemoryStream();
                using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                {
                    zlib.Write(raw, 0, rawLength);
                }

                WriteChunk(png, "IDAT", compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(raw);
            }
        }

        private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            stream.Write(length);

            Span<byte> typeBytes = stackalloc byte[4];
            typeBytes[0] = (byte)type[0];
            typeBytes[1] = (byte)type[1];
            typeBytes[2] = (byte)type[2];
            typeBytes[3] = (byte)type[3];
            stream.Write(typeBytes);
            stream.Write(data);

            var crc = ComputeCrc(typeBytes, data);
            Span<byte> crcBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
            stream.Write(crcBytes);
        }

        private static uint ComputeCrc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var value in type)
            {
                crc = CrcTable[(int)((crc ^ value) & 0xFF)] ^ (crc >> 8);
            }

            foreach (var value in data)
            {
                crc = CrcTable[(int)((crc ^ value) & 0xFF)] ^ (crc >> 8);
            }

            return crc ^ 0xFFFFFFFFu;
        }

        private static uint[] CreateCrcTable()
        {
            var table = new uint[256];
            for (var n = 0u; n < table.Length; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                }

                table[n] = c;
            }

            return table;
        }
    }
}
