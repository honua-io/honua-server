// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal readonly record struct StretchBounds(double Lo, double Hi);

// TileCtes defines tile_bounds (the tile envelope) and tile_ref (its output grid).
internal sealed record ImageTileCommand(string TileCtes, RasterFormat Format, IReadOnlyList<StretchBounds>? StretchBounds)
{
    public required string TileFormat { get; init; }

    public string TileCreationOptions { get; init; } = "";

    public int Columns { get; init; } = 256;

    public int Rows { get; init; } = 256;
}

internal sealed partial class PostgresRasterStore : IRasterStore, IPrimaryRasterGridReader
{
    private const string UnavailableBandNoDataProjection = "NULL::double precision AS nodata_value, FALSE AS uniform_nodata";
    private const string BandNoDataProjection = """
        band_nodata[1] AS nodata_value,
        (SELECT bool_and(val IS NOT DISTINCT FROM band_nodata[1])
         FROM unnest(band_nodata) AS val) AS uniform_nodata
        """;

    private static string BuildExportDataExpression(RasterFormat format, string driver, string options)
        => format == RasterFormat.Raw
            ? "ST_AsBinary(rast, TRUE)"
            : $"ST_AsGDALRaster(rast, '{driver}'{options})";

    private static readonly FrozenSet<string> _allowedOutputFormats = new[] { "GTiff", "PNG", "JPEG", "COG" }.ToFrozenSet(StringComparer.Ordinal);
    private static readonly FrozenSet<string> _allowedZonalStatistics = new[] { "count", "sum", "mean", "min", "max", "stddev", "variance" }.ToFrozenSet(StringComparer.Ordinal);

    // Advisory-lock namespaces for the compute-once-then-persist statistics backfill.
    // Distinct from PostgresRasterImportService.RasterImportLayerLockNamespace (0x0484_5221)
    // so a long-running import never serializes against a metadata read.
    private const int RasterStatisticsLockNamespace = 0x0484_5222;
    private const int LayerStatisticsLockNamespace = 0x0484_5223;

    // A single statistics backfill runs ST_SummaryStats across every pixel of a raster (or
    // every raster in a mosaic) and can exceed a minute on county-scale imagery. The compute
    // is serialized behind a transaction-scoped advisory lock (single-flight), so it is given
    // a dedicated, generous timeout â€” independent of the ~30s request-path command/statement
    // timeout default â€” otherwise the first cold read on a large raster times out and the
    // statistics never persist, retrying forever instead of self-healing.
    private const int StatisticsComputeTimeoutSeconds = 300;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<PostgresRasterStore> _logger;
    private readonly IDatabaseSchemaGuard _schemaGuard;
    private readonly int _maximumStatisticsSampleSlots;
    private readonly string _rasterDataTable;
    private readonly string _rasterStatisticsTable;
    private readonly string _rasterLayerStatisticsTable;
    private readonly string _rasterTilesTable;
    private readonly string _rasterSensorMetadataTable;
    private readonly string _rasterOverviewsTable;
    private readonly string _rasterFootprintsTable;
    private string _featuresTable;
    private readonly RasterBlockSql _blocks;
    private readonly RasterNativeBlockWindow _nativeBlockWindow;

    public PostgresRasterStore(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ILogger<PostgresRasterStore> logger,
        IDatabaseSchemaGuard schemaGuard,
        string? schemaName = null,
        PostgresRasterStatisticsOptions? statisticsOptions = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _schemaGuard = schemaGuard ?? throw new ArgumentNullException(nameof(schemaGuard));
        _maximumStatisticsSampleSlots = statisticsOptions?.MaxDenseSampleSlots
            ?? PostgresRasterStatisticsOptions.MaximumDenseSampleSlots;
        if (_maximumStatisticsSampleSlots is < 1 or > PostgresRasterStatisticsOptions.MaximumDenseSampleSlots)
        {
            throw new ArgumentOutOfRangeException(nameof(statisticsOptions));
        }

        _rasterDataTable = SchemaSearchPath.QualifyTable("raster_data", schemaName);
        _rasterStatisticsTable = SchemaSearchPath.QualifyTable("raster_statistics", schemaName);
        _rasterLayerStatisticsTable = SchemaSearchPath.QualifyTable("raster_layer_statistics", schemaName);
        _rasterTilesTable = SchemaSearchPath.QualifyTable("raster_tiles", schemaName);
        _rasterSensorMetadataTable = SchemaSearchPath.QualifyTable("raster_sensor_metadata", schemaName);
        _rasterOverviewsTable = SchemaSearchPath.QualifyTable("raster_overviews", schemaName);
        _rasterFootprintsTable = SchemaSearchPath.QualifyTable("raster_footprints", schemaName);
        _featuresTable = DatabaseSchema.GetFeaturesTableName(schemaName);
        _blocks = new RasterBlockSql(schemaName);
        _nativeBlockWindow = new RasterNativeBlockWindow(
            _rasterDataTable, SchemaSearchPath.QualifyTable("raster_blocks", schemaName),
            _rasterStatisticsTable);
    }

    internal string? FeatureSchemaName
    {
        init => _featuresTable = DatabaseSchema.GetFeaturesTableName(value);
    }

    private static string RasterHeaderSelectColumns(string noDataProjection = BandNoDataProjection)
        => $"""
            id, layer_id, name, width, height, band_count, pixel_type, srid,
            {noDataProjection},
            upper_left_x, scale_x, skew_x, upper_left_y, skew_y, scale_y,
            ST_XMin(envelope) AS xmin, ST_YMin(envelope) AS ymin,
            ST_XMax(envelope) AS xmax, ST_YMax(envelope) AS ymax,
            acquisition_date, created_at, updated_at
            """;

    public async Task<RasterInfo?> GetRasterInfoAsync(int layerId, long rasterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {RasterHeaderSelectColumns()}
            FROM {_rasterDataTable}
            WHERE layer_id = @layerId AND id = @rasterId
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterId", rasterId);

        var rasters = await ReadUnlessRasterStorageMissingAsync(
            connection, () => ReadRasterInfosAsync(command, cancellationToken), cancellationToken).ConfigureAwait(false) ?? [];
        if (rasters is not [var info, ..])
        {
            PostgresRasterLog.RasterNotFound(_logger, layerId, rasterId);
            return null;
        }

        PostgresRasterLog.RasterInfoRetrieved(_logger, layerId, rasterId, info.Width, info.Height);
        return info;
    }

    public async Task<RasterInfo[]> QueryRastersAsync(
        int layerId,
        RasterSelectionQuery query,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        const string layerWhereClause = "layer_id = @layerId";
        var candidateWhereClauses = new List<string> { layerWhereClause };
        var parameters = new List<(string Name, object Value)> { ("@layerId", layerId) };

        if (query.Geometry is { Length: > 0 })
        {
            var geometryExpr = query.GeometrySrid.HasValue
                ? "ST_Transform(ST_GeomFromWKB(@selectionGeom, @selectionGeomSrid), srid)"
                : "ST_GeomFromWKB(@selectionGeom, srid)";

            candidateWhereClauses.Add($"ST_Intersects(convex_hull, {geometryExpr})");
            parameters.Add(("@selectionGeom", query.Geometry));
            if (query.GeometrySrid.HasValue)
            {
                parameters.Add(("@selectionGeomSrid", query.GeometrySrid.Value));
            }
        }

        var timestampCte = string.Empty;
        var timestampWhereClause = string.Empty;
        if (query.Timestamp.HasValue || query.TimeStart.HasValue)
        {
            timestampCte = $"""
                , selected_time AS (
                    SELECT MAX(COALESCE(acquisition_date, created_at)) AS target_acquisition
                    FROM {_rasterDataTable}
                    WHERE {layerWhereClause}{BuildTimeBoundsClause(query.Timestamp, query.TimeStart, parameters)}
                )
                """;
            timestampWhereClause = "WHERE effective_acquisition = (SELECT target_acquisition FROM selected_time)";
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH candidate AS (
                SELECT {RasterHeaderSelectColumns(query.OmitBandNoData ? UnavailableBandNoDataProjection : BandNoDataProjection)},
                       COALESCE(acquisition_date, created_at) AS effective_acquisition
                FROM {_rasterDataTable}
                WHERE {string.Join("\n  AND ", candidateWhereClauses)}
            )
            {timestampCte}
            SELECT id, layer_id, name, width, height, band_count, pixel_type, srid,
                   nodata_value, uniform_nodata, upper_left_x, scale_x, skew_x, upper_left_y, skew_y, scale_y,
                   xmin, ymin, xmax, ymax, acquisition_date, created_at, updated_at
            FROM candidate
            {timestampWhereClause}
            ORDER BY effective_acquisition DESC, created_at DESC, id DESC
            """;

        foreach (var (name, value) in parameters)
        {
            AddParameter(command, name, value);
        }

        var rasters = await ReadUnlessRasterStorageMissingAsync(
            connection, () => ReadRasterInfosAsync(command, cancellationToken), cancellationToken).ConfigureAwait(false) ?? [];

        PostgresRasterLog.RasterListRetrieved(_logger, layerId, rasters.Length);
        return rasters;
    }

    public async Task<RasterCatalogPage> QueryCatalogAsync(
        int layerId,
        RasterCatalogQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var (ctePrefix, parameters) = BuildCatalogFilterCte(layerId, query);
        var wantsAggregate = query.IncludeTotalCount || query.IncludeAggregateExtent;

        await using var command = connection.CreateCommand();
        command.CommandText = BuildCatalogCommandText(ctePrefix, query, includeAggregate: wantsAggregate);
        foreach (var (name, value) in parameters)
        {
            AddParameter(command, name, value);
        }

        var rasters = new List<RasterInfo>();
        long totalCount;
        RasterExtent? aggregateExtent = null;

        var reader = await ReadUnlessRasterStorageMissingAsync(
            connection, () => command.ExecuteReaderAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        if (reader is null)
        {
            return new RasterCatalogPage { Rasters = rasters, TotalCount = 0, PredicatePushedDown = true };
        }

        await using (reader)
        {
            var ordinals = RasterInfoOrdinals.Resolve(reader);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rasters.Add(ReadRasterInfo(reader, ordinals));
            }

            totalCount = rasters.Count;

            if (wantsAggregate && await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)
                && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                totalCount = reader.GetInt64(reader.GetOrdinal("total"));

                if (query.IncludeAggregateExtent)
                {
                    var xMinOrd = reader.GetOrdinal("agg_xmin");
                    var yMinOrd = reader.GetOrdinal("agg_ymin");
                    var xMaxOrd = reader.GetOrdinal("agg_xmax");
                    var yMaxOrd = reader.GetOrdinal("agg_ymax");
                    var sridOrd = reader.GetOrdinal("agg_srid");

                    if (!reader.IsDBNull(xMinOrd))
                    {
                        aggregateExtent = new RasterExtent
                        {
                            XMin = reader.GetDouble(xMinOrd),
                            YMin = reader.GetDouble(yMinOrd),
                            XMax = reader.GetDouble(xMaxOrd),
                            YMax = reader.GetDouble(yMaxOrd),
                            Srid = reader.IsDBNull(sridOrd) ? null : reader.GetInt32(sridOrd),
                        };
                    }
                }
            }
        }

        stopwatch.Stop();

        var rowsScanned = query.IncludeTotalCount ? totalCount : rasters.Count;
        PostgresRasterLog.CatalogQueryExecuted(
            _logger, layerId, rowsScanned, rasters.Count, stopwatch.Elapsed.TotalMilliseconds);

        return new RasterCatalogPage
        {
            Rasters = rasters,
            TotalCount = totalCount,
            AggregateExtent = aggregateExtent,
            RowsScanned = rowsScanned,
            RowsReturned = rasters.Count,
            ProviderDuration = stopwatch.Elapsed,
            PredicatePushedDown = true,
        };
    }

    private (string CtePrefix, List<(string Name, object Value)> Parameters) BuildCatalogFilterCte(
        int layerId,
        RasterCatalogQuery query)
    {
        var parameters = new List<(string Name, object Value)> { ("@layerId", layerId) };
        var cteParts = new List<string>();
        var whereClauses = new List<string> { "layer_id = @layerId" };
        var fromClause = _rasterDataTable + " rd";

        // Representative native SRID for the layer; used to project the filter box into the raster
        // coordinate system so the bbox overlap stays in one CRS (and index-eligible).
        var layerSridExpr =
            $"(SELECT srid FROM {_rasterDataTable} WHERE layer_id = @layerId AND srid IS NOT NULL AND srid > 0 LIMIT 1)";

        if (query.SpatialPredicate is { } predicate)
        {
            string filterGeom;
            parameters.Add(("@fxmin", predicate.XMin));
            parameters.Add(("@fymin", predicate.YMin));
            parameters.Add(("@fxmax", predicate.XMax));
            parameters.Add(("@fymax", predicate.YMax));

            if (predicate.Srid is { } filterSrid)
            {
                parameters.Add(("@fsrid", filterSrid));
                filterGeom =
                    $"ST_Transform(ST_MakeEnvelope(@fxmin, @fymin, @fxmax, @fymax, @fsrid), COALESCE({layerSridExpr}, @fsrid))";
            }
            else
            {
                // No filter SRID: the box is assumed to already be in the footprint's native CRS.
                filterGeom = $"ST_MakeEnvelope(@fxmin, @fymin, @fxmax, @fymax, COALESCE({layerSridExpr}, 0))";
            }

            cteParts.Add($"filter_env AS MATERIALIZED (SELECT {filterGeom} AS geom)");
            fromClause += " CROSS JOIN filter_env fe";
            whereClauses.Add("rd.envelope && fe.geom");

            // Exact predicate: an explicit (non-envelope) relationship on a real geometry refines the
            // index-eligible envelope pre-filter with the corresponding PostGIS relate against the
            // footprint rectangle. The `&&` box above keeps the GiST index eligible; the exact test
            // then removes footprints whose bounding box overlaps but whose geometry does not satisfy
            // the requested relationship.
            if (predicate.Geometry is { Length: > 0 } shapeWkb &&
                predicate.Relation != RasterCatalogSpatialRelation.EnvelopeIntersects)
            {
                parameters.Add(("@fgeom", shapeWkb));
                var shapeGeom = predicate.Srid is not null
                    ? $"ST_Transform(ST_GeomFromWKB(@fgeom, @fsrid), COALESCE({layerSridExpr}, @fsrid))"
                    : $"ST_GeomFromWKB(@fgeom, COALESCE({layerSridExpr}, 0))";

                cteParts.Add($"filter_shape AS MATERIALIZED (SELECT {shapeGeom} AS geom)");
                fromClause += " CROSS JOIN filter_shape fs";
                whereClauses.Add(ExactSpatialPredicateSql(predicate.Relation));
            }
        }

        if (query.ObjectIds is { } objectIds)
        {
            parameters.Add(("@objectIds", objectIds.ToArray()));
            whereClauses.Add("id = ANY(@objectIds)");
        }

        if (query.Timestamp.HasValue || query.TimeStart.HasValue)
        {
            cteParts.Add($"""
                selected_time AS (
                    SELECT MAX(COALESCE(acquisition_date, created_at)) AS target_acquisition
                    FROM {_rasterDataTable}
                    WHERE layer_id = @layerId{BuildTimeBoundsClause(query.Timestamp, query.TimeStart, parameters)}
                )
                """);
            whereClauses.Add("COALESCE(acquisition_date, created_at) = (SELECT target_acquisition FROM selected_time)");
        }

        var filteredCte = $"""
            filtered AS (
                SELECT {RasterHeaderSelectColumns()},
                       COALESCE(acquisition_date, created_at) AS effective_acquisition
                FROM {fromClause}
                WHERE {string.Join("\n                  AND ", whereClauses)}
            )
            """;

        cteParts.Add(filteredCte);
        var ctePrefix = "WITH " + string.Join(",\n", cteParts);
        return (ctePrefix, parameters);
    }

    private static string ExactSpatialPredicateSql(RasterCatalogSpatialRelation relation) => relation switch
    {
        RasterCatalogSpatialRelation.Contains => "ST_Contains(rd.envelope, fs.geom)",
        RasterCatalogSpatialRelation.Within => "ST_Within(rd.envelope, fs.geom)",
        RasterCatalogSpatialRelation.Overlaps => "ST_Overlaps(rd.envelope, fs.geom)",
        _ => "ST_Intersects(rd.envelope, fs.geom)",
    };

    // Newest-batch time bounds: an instant (or a GSR extent end) caps the effective acquisition
    // from above, and an extent start bounds it from below, so the selected batch is the newest
    // acquisition inside the requested window.
    private static string BuildTimeBoundsClause(
        DateTimeOffset? timestamp,
        DateTimeOffset? timeStart,
        List<(string Name, object Value)> parameters)
    {
        var clause = string.Empty;
        if (timestamp is { } end)
        {
            clause += "\n  AND COALESCE(acquisition_date, created_at) <= @timestamp";
            parameters.Add(("@timestamp", end.UtcDateTime));
        }

        if (timeStart is { } start)
        {
            clause += "\n  AND COALESCE(acquisition_date, created_at) >= @timeStart";
            parameters.Add(("@timeStart", start.UtcDateTime));
        }

        return clause;
    }

    private static string BuildCatalogCommandText(string ctePrefix, RasterCatalogQuery query, bool includeAggregate)
    {
        var pagingClause = query.Limit is { } limit
            ? $"LIMIT {limit.ToString(CultureInfo.InvariantCulture)} OFFSET {Math.Max(0, query.Offset).ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;

        var rowsSql = $"""
            {ctePrefix}
            SELECT id, layer_id, name, width, height, band_count, pixel_type, srid,
                   nodata_value, uniform_nodata, upper_left_x, scale_x, skew_x, upper_left_y, skew_y, scale_y,
                   xmin, ymin, xmax, ymax, acquisition_date, created_at, updated_at
            FROM filtered
            ORDER BY effective_acquisition DESC, created_at DESC, id DESC
            {pagingClause}
            """;

        if (!includeAggregate)
        {
            return rowsSql;
        }

        var aggregateSql = $"""
            {ctePrefix}
            SELECT COUNT(*)::bigint AS total,
                   MIN(xmin) AS agg_xmin,
                   MIN(ymin) AS agg_ymin,
                   MAX(xmax) AS agg_xmax,
                   MAX(ymax) AS agg_ymax,
                   MAX(srid) AS agg_srid
            FROM filtered
            """;

        return rowsSql + ";\n" + aggregateSql;
    }

    internal async Task<string> ExplainCatalogQueryAsync(
        int layerId,
        RasterCatalogQuery query,
        CancellationToken cancellationToken = default)
    {
        query.Validate();
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var (ctePrefix, parameters) = BuildCatalogFilterCte(layerId, query);
        var rowsSql = BuildCatalogCommandText(ctePrefix, query, includeAggregate: false);

        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN (ANALYZE, FORMAT TEXT) " + rowsSql;
        foreach (var (name, value) in parameters)
        {
            AddParameter(command, name, value);
        }

        var builder = new StringBuilder();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            builder.AppendLine(reader.GetString(0));
        }

        return builder.ToString();
    }

    // ----- Empty clip-extent export (GSR exportImage no-data contract) ------
    // A populated export frames the raster onto the clip envelope. When the layer holds
    // no raster reaching that envelope there is nothing to frame, and ST_Clip's empty SRID-0
    // result cannot be warped onto the frame grid at all, so the canvas is built on its own here
    // and the band layout is copied from any raster of the layer. The result is encoded by the
    // same GDAL driver and creation options a populated export of this layer would use, so a
    // client tiling across the layer edge gets images of one shape on both sides of it.

    public async Task<RasterResult> ExportEmptyExtentAsync(
        int layerId,
        RasterQuery query,
        CancellationToken cancellationToken = default)
    {
        ValidateEmptyExtentQuery(query);

        // Find one source raster to provide the layer's output layout. The source expression below
        // deliberately mirrors the populated export pipeline: selection and rendering functions
        // can change both the band count and the pixel type before the empty canvas is assembled.
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var referenceIdValue = await ReadEmptyExtentReferenceIdAsync(connection, layerId, cancellationToken).ConfigureAwait(false);
        if (referenceIdValue is null || referenceIdValue == DBNull.Value)
        {
            // The layer holds no raster at all, so there is no band layout to copy and no empty
            // image to describe. The caller reports not-found rather than inventing a shape.
            return new RasterResult
            {
                Data = Array.Empty<byte>(),
                ContentType = query.OutputFormat.ToContentType(),
                Width = 0,
                Height = 0
            };
        }

        var referenceRasterId = Convert.ToInt64(referenceIdValue, CultureInfo.InvariantCulture);
        return await ExportEmptyExtentForRasterAsync(
            connection, new SingleRasterExport(layerId, referenceRasterId, query), cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterResult> ExportEmptyExtentForRasterAsync(
        DbConnection connection, SingleRasterExport request, CancellationToken cancellationToken)
    {
        var (layerId, referenceRasterId, query) = request;
        var clip = query.ClipRegion!.Value;
        var formatName = query.OutputFormat.ToGdalDriverName();
        var effectiveFormat = formatName;
        var creationOptionsClause = BuildCreationOptionsClause(BuildExportCreationOptions(query, effectiveFormat));
        if (formatName == "COG")
        {
            (effectiveFormat, creationOptionsClause) = await ResolveCogOptionsAsync(
                connection, blockSize: 512, includeOverviewResampling: true, cancellationToken).ConfigureAwait(false);
        }
        var sourceExpr = "raster";
        var sourceParams = new List<(string Name, object Value)>();
        if (query.Bands is { Length: > 0 } bands)
        {
            if (bands.Any(static band => band <= 0))
            {
                throw new ArgumentException("Raster band numbers must be positive.", nameof(request));
            }

            sourceExpr = "ST_Band(raster, @bands)";
            sourceParams.Add(("@bands", bands));
        }
        else if (ShouldCapDisplayBands(query))
        {
            sourceExpr = BuildDisplayBandCapExpression(
                sourceExpr, FourthBandAlphaSql(query.OutputFormat, "id = @referenceRasterId"));
        }

        if (query.BandArithmetic is { } bandArithmetic)
        {
            sourceExpr = BuildBandArithmeticExpression(sourceExpr, bandArithmetic);
        }

        if (query.Terrain is { } terrain)
        {
            sourceExpr = BuildTerrainExpression(sourceExpr, terrain);
        }

        if (query.Stretch is { } stretch && CanResolveStretchBounds(stretch, query.BandArithmetic, query.Terrain))
        {
            var stretchBounds = await ResolveStretchBoundsAsync(
                connection, stretch, layerId, referenceRasterId, query.Bands, cancellationToken).ConfigureAwait(false);
            if (ShouldCapDisplayBands(query))
            {
                stretchBounds = CapDisplayStretchBounds(stretchBounds, query.OutputFormat);
            }

            if (stretchBounds is { Count: > 0 })
            {
                sourceExpr = BuildStretchedDisplayExpression(sourceExpr, stretchBounds);
            }
        }

        if (IsUnrenderedPicture(query))
        {
            sourceExpr = await ApplyDefaultDisplayStretchAsync(
                sourceExpr,
                new SourceRangeRequest { Connection = connection, LayerId = layerId, RasterIds = [referenceRasterId], Bands = query.Bands },
                cancellationToken).ConfigureAwait(false);
        }

        if (query.Colormap is { Entries.Count: > 0 } colormap)
        {
            sourceExpr = BuildColormapExpression(sourceExpr, colormap);
        }

        // Mirror the populated frame's SRID resolution: an explicit output SRID wins, otherwise the
        // clip geometry's SRID, otherwise the transformed reference raster's own SRID.
        var clipSridIsKnown = clip.Srid is > 0;
        var geometryExpr = clipSridIsKnown
            ? "ST_GeomFromWKB(@clipGeom, @clipSrid)"
            : "ST_GeomFromWKB(@clipGeom, ST_SRID(s.rast))";
        var sourceSridExpr = clipSridIsKnown ? "@clipSrid" : "ST_SRID(s.rast)";
        var targetSridExpr = query.OutputSrid is > 0 ? "@outputSrid" : sourceSridExpr;

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH reference AS (
                SELECT {_blocks.Coarsest("rd")} AS raster
                FROM {_rasterDataTable} rd
                WHERE rd.layer_id = @layerId AND rd.id = @referenceRasterId
            ),
            source AS (
                SELECT {sourceExpr} AS rast
                FROM reference
                WHERE raster IS NOT NULL
            ),
            frame_bounds AS (
                SELECT ST_Envelope(ST_Transform({geometryExpr}, {targetSridExpr})) AS geom,
                       {targetSridExpr} AS srid
                FROM source s
            ),
            frame_grid AS (
                SELECT ST_MakeEmptyRaster(
                    @outputWidth, @outputHeight,
                    ST_XMin(b.geom), ST_YMax(b.geom),
                    (ST_XMax(b.geom) - ST_XMin(b.geom)) / @outputWidth::double precision,
                    -((ST_YMax(b.geom) - ST_YMin(b.geom)) / @outputHeight::double precision),
                    0.0, 0.0, b.srid) AS rast
                FROM frame_bounds b
            ),
            transformed AS (
                SELECT ST_AddBand(g.rast, ARRAY(
                           SELECT ROW(NULL, m.pixeltype, COALESCE(m.nodatavalue, 0), COALESCE(m.nodatavalue, 0))::addbandarg
                           FROM generate_series(1, ST_NumBands(s.rast)) AS n,
                                LATERAL ST_BandMetaData(s.rast, n) AS m
                           ORDER BY n)) AS rast
                FROM frame_grid g, source s
            )
            SELECT {BuildExportDataExpression(query.OutputFormat, effectiveFormat, creationOptionsClause)} AS data,
                   ST_Width(rast) AS width,
                   ST_Height(rast) AS height,
                   ST_SRID(rast) AS srid,
                   ST_NumBands(rast) AS band_count,
                   ST_BandPixelType(rast, 1) AS pixel_type,
                   ST_XMin(ST_Envelope(rast)) AS xmin,
                   ST_YMin(ST_Envelope(rast)) AS ymin,
                   ST_XMax(ST_Envelope(rast)) AS xmax,
                   ST_YMax(ST_Envelope(rast)) AS ymax
            FROM transformed
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@referenceRasterId", referenceRasterId);
        AddParameter(command, "@clipGeom", clip.Geometry);
        if (clipSridIsKnown)
        {
            AddParameter(command, "@clipSrid", clip.Srid!.Value);
        }

        AddParameter(command, "@outputWidth", query.OutputWidth!.Value);
        AddParameter(command, "@outputHeight", query.OutputHeight!.Value);
        if (query.OutputSrid is > 0)
        {
            AddParameter(command, "@outputSrid", query.OutputSrid.Value);
        }

        foreach (var (name, value) in sourceParams)
        {
            AddParameter(command, name, value);
        }

        await using var reader = await ExecuteRasterExportReaderAsync(command, cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new RasterResult
            {
                Data = Array.Empty<byte>(),
                ContentType = query.OutputFormat.ToContentType(),
                Width = 0,
                Height = 0
            };
        }

        var dataOrd = reader.GetOrdinal("data");
        var widthOrd = reader.GetOrdinal("width");
        var heightOrd = reader.GetOrdinal("height");
        var sridOrd = reader.GetOrdinal("srid");
        var bandCountOrd = reader.GetOrdinal("band_count");
        var pixelTypeOrd = reader.GetOrdinal("pixel_type");
        var xminOrd = reader.GetOrdinal("xmin");
        var yminOrd = reader.GetOrdinal("ymin");
        var xmaxOrd = reader.GetOrdinal("xmax");
        var ymaxOrd = reader.GetOrdinal("ymax");

        var data = await ReadExportDataAsync(reader, dataOrd, cancellationToken).ConfigureAwait(false);
        if (query.OutputFormat == RasterFormat.Raw)
        {
            return PostgresRasterRawDecoder.Decode(data);
        }

        var width = await reader.GetFieldValueAsync<int>(widthOrd, cancellationToken).ConfigureAwait(false);
        var height = await reader.GetFieldValueAsync<int>(heightOrd, cancellationToken).ConfigureAwait(false);
        var srid = await reader.GetFieldValueAsync<int>(sridOrd, cancellationToken).ConfigureAwait(false);
        var bandCount = await reader.GetFieldValueAsync<int>(bandCountOrd, cancellationToken).ConfigureAwait(false);
        var pixelType = await reader.IsDBNullAsync(pixelTypeOrd, cancellationToken).ConfigureAwait(false) ? null : await reader.GetFieldValueAsync<string>(pixelTypeOrd, cancellationToken).ConfigureAwait(false);
        // Trunk's export path encodes every supported format through ST_AsGDALRaster, so the
        // canvas needs no post-encode reshaping.

        return new RasterResult
        {
            Data = data,
            ContentType = query.OutputFormat.ToContentType(),
            Width = width,
            Height = height,
            Srid = srid,
            BandCount = bandCount,
            PixelType = pixelType,
            Extent = new RasterExtent
            {
                XMin = await reader.GetFieldValueAsync<double>(xminOrd, cancellationToken).ConfigureAwait(false),
                YMin = await reader.GetFieldValueAsync<double>(yminOrd, cancellationToken).ConfigureAwait(false),
                XMax = await reader.GetFieldValueAsync<double>(xmaxOrd, cancellationToken).ConfigureAwait(false),
                YMax = await reader.GetFieldValueAsync<double>(ymaxOrd, cancellationToken).ConfigureAwait(false),
                Srid = srid
            }
        };
    }

    public async Task<RasterResult> ExportImageAsync(int layerId, long rasterId, RasterQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NativeBlockExport? request = RasterNativeBlockWindow.Plan(query) is { } window
            ? new NativeBlockExport(layerId, rasterId, window)
            : null;
        RasterBlockCanvas? canvas;
        await using (var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            var native = request is { } first
                ? await _nativeBlockWindow.TryReadCanvasAsync(connection, first, cancellationToken).ConfigureAwait(false)
                : default;
            canvas = native.Canvas;
            if (canvas is null)
            {
                var fallback = await PreparePostgisExportAsync(
                    connection, new SingleRasterExport(layerId, rasterId, query), cancellationToken).ConfigureAwait(false);
                // Retry once after statistics backfill. SQL can reuse the computed range even if persistence failed.
                if (native.NeedsStatistics && fallback.DisplayStats.Length > 0 && request is { } retry)
                {
                    canvas = (await _nativeBlockWindow.TryReadCanvasAsync(connection, retry, cancellationToken).ConfigureAwait(false)).Canvas;
                }

                if (canvas is null)
                {
                    return await ExportPostgisImageAsync(connection, fallback, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // The canvas owns its samples. Release the database slot before interpolation and encoding.
        var image = canvas.ToResult(cancellationToken);
        PostgresRasterLog.ImageExported(_logger, layerId, rasterId, image.Width, image.Height, image.Data.Length);
        return image;
    }

    private async Task<RasterResult> ExportPostgisImageAsync(
        DbConnection connection, PostgisExport fallback, CancellationToken cancellationToken)
    {
        var (export, formatName, displayStats) = fallback;
        var (layerId, rasterId, query) = export;

        // Build raster expression with chained transformations
        const string sourcePixels = "export_source.pixels";
        var rasterExpr = sourcePixels;
        var extraParams = new List<(string Name, object Value)>();
        var hasOutputDimensions = query.OutputWidth is > 0 && query.OutputHeight is > 0;

        // When the output must cover the clip envelope (GSR exportImage bbox), steps 3 and 4
        // are replaced by the frame CTEs below, which warp the pipeline output onto a grid spanning
        // the envelope in the output SRID at the exact requested size.
        var frameClipExtent = ShouldFrameClipExtent(query, hasOutputDimensions);

        var displayBounds = BuildAutoTileStretchBounds(displayStats);
        // Byte-range pixels need the same explicit alpha mask as stretched pixels.
        var grayRange = displayBounds?[0] ?? new StretchBounds(0, byte.MaxValue);
        var framedGray = frameClipExtent && CanFrameGrayPng(query, displayStats, grayRange);
        if (framedGray)
        {
            rasterExpr = PrepareGraySource(sourcePixels, grayRange, query.ResamplingAlgorithm);
        }

        // 1. Clip to region if specified
        if (query.ClipRegion is { } clip)
        {
            rasterExpr = BuildClipExpression(
                rasterExpr, clip, sourcePixels, "@clipGeom", "@clipSrid", extraParams, keepEdgePixels: frameClipExtent);
        }

        // 1a. Second clip from a renderingRule Clip raster function (area-of-interest mask).
        if (query.RenderingClip is { } renderClip)
        {
            rasterExpr = BuildClipExpression(rasterExpr, renderClip, sourcePixels, "@renderClipGeom", "@renderClipSrid", extraParams);
        }

        if (query.Bands is { Length: > 0 } bands)
        {
            rasterExpr = $"ST_Band({rasterExpr}, @bands)";
            extraParams.Add(("@bands", bands));
        }
        else if (!framedGray && ShouldCapDisplayBands(query))
        {
            rasterExpr = BuildDisplayBandCapExpression(
                rasterExpr, FourthBandAlphaSql(query.OutputFormat, "id = @rasterId"));
        }

        // 1a-i. Apply band arithmetic (renderingRule BandArithmetic) BETWEEN the band
        // selection and the stretch. This collapses two source bands into a single
        // analytic band (e.g. NDVI) via a vetted, hardcoded ST_MapAlgebra formula.
        if (query.BandArithmetic is { } bandArithmetic)
        {
            rasterExpr = BuildBandArithmeticExpression(rasterExpr, bandArithmetic);
        }

        // 1a-ii. Apply an inline terrain function (renderingRule Hillshade/Slope/Aspect) over the
        // elevation band. Mutually exclusive with band arithmetic (validated by the planner).
        if (query.Terrain is { } terrain)
        {
            rasterExpr = BuildTerrainExpression(rasterExpr, terrain);
        }

        // 1b. Apply display stretch (renderingRule Stretch) on the selected bands.
        if (query.Stretch is { } stretch && CanResolveStretchBounds(stretch, query.BandArithmetic, query.Terrain))
        {
            var stretchBounds = await ResolveStretchBoundsAsync(
                connection, stretch, layerId, rasterId, query.Bands, cancellationToken).ConfigureAwait(false);
            if (ShouldCapDisplayBands(query))
            {
                stretchBounds = CapDisplayStretchBounds(stretchBounds, query.OutputFormat);
            }

            if (stretchBounds is { Count: > 0 })
            {
                rasterExpr = BuildStretchedDisplayExpression(rasterExpr, stretchBounds);
            }
        }

        if (!framedGray && displayBounds is { Count: > 0 })
        {
            rasterExpr = BuildStretchedDisplayExpression(rasterExpr, displayBounds);
        }

        // 1c. Apply pseudocolour colormap (renderingRule Colormap) to band 1.
        if (query.Colormap is { Entries.Count: > 0 } colormap)
        {
            rasterExpr = BuildColormapExpression(rasterExpr, colormap);
        }

        var resamplingAlgorithm = ResolveResamplingAlgorithm(query.ResamplingAlgorithm);
        rasterExpr = ApplyExportSpatialTransforms(rasterExpr, query, extraParams);

        var sourceCteName = frameClipExtent ? "frame_source" : "transformed";
        var frameCtes = frameClipExtent
            ? BuildClipExtentFrameCtes(sourceCteName, query.ClipRegion!.Value, query.OutputSrid, resamplingAlgorithm)
            : string.Empty;

        // COG export: use creation options for proper internal tiling.
        var creationOptionsClause = "";
        var effectiveFormat = formatName;
        const int exportBlockSize = 512;
        if (formatName == "COG")
        {
            (effectiveFormat, creationOptionsClause) = await ResolveCogOptionsAsync(
                connection, blockSize: exportBlockSize,
                includeOverviewResampling: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            creationOptionsClause = BuildCreationOptionsClause(BuildExportCreationOptions(query, effectiveFormat));
        }

        var outputPixels = framedGray ? BuildFramedGrayPng(grayRange) : "rast";
        await using var command = connection.CreateCommand();
        // Keep the source window and final raster in their own executor projections.
        // Pulling either up repeats the raster work for every downstream metadata expression.
        command.CommandText = $"""
            WITH {sourceCteName} AS (
                SELECT {rasterExpr} AS rast
                FROM {_rasterDataTable} rd,
                     LATERAL (SELECT {BuildSingleExportPixels(query)} AS pixels OFFSET 0) AS export_source
                WHERE rd.layer_id = @layerId AND rd.id = @rasterId
            ){frameCtes}
            SELECT {BuildExportDataExpression(query.OutputFormat, effectiveFormat, creationOptionsClause)} AS data,
                   ST_Width(rast) AS width,
                   ST_Height(rast) AS height,
                   ST_SRID(rast) AS srid,
                   ST_NumBands(rast) AS band_count,
                   ST_XMin(ST_Envelope(rast)) AS xmin,
                   ST_YMin(ST_Envelope(rast)) AS ymin,
                   ST_XMax(ST_Envelope(rast)) AS xmax,
                   ST_YMax(ST_Envelope(rast)) AS ymax
            FROM (SELECT {outputPixels} AS rast FROM transformed OFFSET 0) AS export_result
            WHERE rast IS NOT NULL
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterId", rasterId);
        foreach (var (name, value) in extraParams)
        {
            AddParameter(command, name, value);
        }

        await using var reader = await ExecuteRasterExportReaderAsync(command, cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // An outside window still covers the requested grid. Use this raster's band layout.
            await reader.DisposeAsync().ConfigureAwait(false);
            return frameClipExtent
                ? await ExportEmptyExtentForRasterAsync(connection, export, cancellationToken).ConfigureAwait(false)
                : RasterNotFound(export);
        }

        var dataOrd = reader.GetOrdinal("data");
        var widthOrd = reader.GetOrdinal("width");
        var heightOrd = reader.GetOrdinal("height");
        var sridOrd = reader.GetOrdinal("srid");
        var bandCountOrd = reader.GetOrdinal("band_count");
        var xminOrd = reader.GetOrdinal("xmin");
        var yminOrd = reader.GetOrdinal("ymin");
        var xmaxOrd = reader.GetOrdinal("xmax");
        var ymaxOrd = reader.GetOrdinal("ymax");

        var data = await ReadExportDataAsync(reader, dataOrd, cancellationToken).ConfigureAwait(false);
        if (query.OutputFormat == RasterFormat.Raw)
        {
            return PostgresRasterRawDecoder.Decode(data);
        }

        var width = await reader.GetFieldValueAsync<int>(widthOrd, cancellationToken).ConfigureAwait(false);
        var height = await reader.GetFieldValueAsync<int>(heightOrd, cancellationToken).ConfigureAwait(false);
        var srid = await reader.GetFieldValueAsync<int>(sridOrd, cancellationToken).ConfigureAwait(false);
        var bandCount = await reader.GetFieldValueAsync<int>(bandCountOrd, cancellationToken).ConfigureAwait(false);
        var extent = new RasterExtent
        {
            XMin = await reader.GetFieldValueAsync<double>(xminOrd, cancellationToken).ConfigureAwait(false),
            YMin = await reader.GetFieldValueAsync<double>(yminOrd, cancellationToken).ConfigureAwait(false),
            XMax = await reader.GetFieldValueAsync<double>(xmaxOrd, cancellationToken).ConfigureAwait(false),
            YMax = await reader.GetFieldValueAsync<double>(ymaxOrd, cancellationToken).ConfigureAwait(false),
            Srid = srid
        };

        PostgresRasterLog.ImageExported(_logger, layerId, rasterId, width, height, data.Length);

        return new RasterResult
        {
            Data = data,
            ContentType = query.OutputFormat.ToContentType(),
            Width = width,
            Height = height,
            Srid = srid,
            BandCount = bandCount,
            Extent = extent
        };
    }

    // Exports resample with the caller's algorithm, so they read native cells, never an overview.
    // An inverted clip keeps everything outside its geometry, so it needs every block.
    private string BuildExportPixels(RasterQuery query)
    {
        return query.ClipRegion is { Inverted: false } clip
            ? AoiPixels(clip.Srid)
            : _blocks.All("rd");
    }

    internal static string[] BuildExportCreationOptions(RasterQuery query, string formatName)
    {
        var options = new List<string>();

        if (string.Equals(formatName, "JPEG", StringComparison.Ordinal))
        {
            if (query.Quality.HasValue)
            {
                var quality = PostgresRasterGdalOptions.ClampJpegQuality(query.Quality.Value);
                options.Add(string.Create(CultureInfo.InvariantCulture, $"QUALITY={quality}"));
            }

            return [.. options];
        }

        if (!string.Equals(formatName, "GTiff", StringComparison.Ordinal) || !query.TiffCompression.HasValue)
        {
            return [.. options];
        }

        switch (query.TiffCompression.Value)
        {
            case TiffCompression.None:
                options.Add("COMPRESS=NONE");
                break;
            case TiffCompression.LZW:
                options.Add("COMPRESS=LZW");
                break;
            case TiffCompression.Deflate:
                options.Add("COMPRESS=DEFLATE");
                break;
            case TiffCompression.JPEG:
                options.Add("COMPRESS=JPEG");
                if (query.Quality.HasValue)
                {
                    var quality = PostgresRasterGdalOptions.ClampJpegQuality(query.Quality.Value);
                    options.Add(string.Create(CultureInfo.InvariantCulture, $"JPEG_QUALITY={quality}"));
                }
                break;
        }

        return [.. options];
    }

    private static string BuildCreationOptionsClause(string[] creationOptions)
    {
        if (creationOptions.Length == 0)
        {
            return string.Empty;
        }

        var quotedOptions = creationOptions.Select(static option => $"'{option}'");
        return $", ARRAY[{string.Join(", ", quotedOptions)}]";
    }

    // ----- Display stretch execution (renderingRule Stretch) -------------------
    // A stretch linearly rescales each band's pixel values onto the 8-bit display
    // range, clamping out-of-range values. Bounds are derived on the C# side from
    // the cached band statistics/histograms; the rescale itself is pushed into the
    // PostGIS pipeline through ST_MapAlgebra so it composes with clip/band/resize.

    internal static string BuildStretchMapAlgebraExpression(double lo, double hi)
    {
        var loText = FormatStretchNumber(lo);
        var hiText = FormatStretchNumber(hi);
        return $"LEAST(255.0, GREATEST(0.0, ([rast.val] - {loText}) * 255.0 / ({hiText} - {loText})))";
    }

    internal static string BuildStretchedRasterExpression(string baseExpr, IReadOnlyList<StretchBounds> bounds)
    {
        if (bounds.Count == 0)
        {
            return baseExpr;
        }

        if (bounds.Count == 1)
        {
            return BuildStretchedBandExpression(baseExpr, 1, bounds[0]);
        }

        // The base can contain the complete corrected-nearest sampler. Do not embed
        // that tree once per band: PostgreSQL would plan and execute each copy.
        // MATERIALIZED prevents inlining the input back into each band.
        const string input = "stretch_input.rast";
        var first = BuildStretchedBandExpression(input, 1, bounds[0]);
        var rest = string.Join(
            ", ",
            Enumerable.Range(2, bounds.Count - 1)
                .Select(band => BuildStretchedBandExpression(input, band, bounds[band - 1])));
        return $"(WITH stretch_input AS MATERIALIZED (SELECT {baseExpr} AS rast) "
            + $"SELECT ST_AddBand({first}, ARRAY[{rest}]::raster[]) FROM stretch_input)";
    }

    private static string BuildStretchedBandExpression(string baseExpr, int band, StretchBounds bounds)
    {
        var expression = BuildStretchMapAlgebraExpression(bounds.Lo, bounds.Hi);
        var bandText = band.ToString(CultureInfo.InvariantCulture);
        return $"ST_MapAlgebra({baseExpr}, {bandText}, '8BUI', '{expression}', NULL::double precision)";
    }

    internal static string BuildTileDisplayRasterExpression(
        string sourceExpression, string gridExpression, RasterFormat format,
        IReadOnlyList<StretchBounds>? stretchBounds,
        RecordedAlphaSql? recordedAlpha = null)
    {
        var alpha = recordedAlpha ?? RecordedAlphaSql.None;
        var displayStretchBounds = CapDisplayStretchBounds(stretchBounds, format);
        if (format != RasterFormat.PNG)
        {
            var preparedSource = format == RasterFormat.JPEG
                ? BuildDisplayBandCapExpression(sourceExpression, RecordedAlphaSql.None.FourthBand)
                : sourceExpression;
            var nonPngStretched = displayStretchBounds is { Count: > 0 }
                ? BuildStretchedDisplayExpression(preparedSource, displayStretchBounds)
                : preparedSource;
            return RasterGridFrameSql.FrameAlignedRaster(nonPngStretched, gridExpression);
        }

        var colorInput = SelectDisplayBands("i.rast", "i.fourth_band_is_alpha");
        var stretched = displayStretchBounds is { Count: > 0 }
            ? BuildStretchedDisplayExpression(colorInput, displayStretchBounds)
            : colorInput;
        var grayExpression = displayStretchBounds is { Count: > 0 }
            ? BuildStretchMapAlgebraExpression(displayStretchBounds[0].Lo, displayStretchBounds[0].Hi)
            : "LEAST(255.0, GREATEST(0.0, [rast.val]))";
        var framedBand = RasterGridFrameSql.FrameAlignedRaster("ST_Band(i.rast, 1)", "i.grid");
        var framedAlpha = RasterGridFrameSql.FrameAlignedRaster("i.rast", "i.grid");
        var framedColor = RasterGridFrameSql.FrameAlignedRaster(stretched, "i.grid");
        return $"""
            (
                WITH display_input AS MATERIALIZED (
                    SELECT {sourceExpression} AS rast, {gridExpression} AS grid,
                           ({alpha.SecondBand}) AS second_band_is_alpha,
                           ({alpha.FourthBand}) AS fourth_band_is_alpha
                )
                SELECT CASE
                    WHEN i.second_band_is_alpha
                     AND ST_NumBands(i.rast) = 2
                     AND ST_BandPixelType(i.rast, 1) IN ('8BUI', '16BUI')
                     AND ST_BandPixelType(i.rast, 2) = ST_BandPixelType(i.rast, 1)
                    THEN (
                        WITH alpha_input AS MATERIALIZED (
                            SELECT {framedAlpha} AS rast
                        )
                        SELECT ST_AddBand(
                            ST_SetBandNoDataValue(
                                ST_MapAlgebra(a.rast, 1, '8BUI', '{grayExpression}', 0), 1, NULL::double precision),
                            ST_SetBandNoDataValue({BuildByteAlphaExpression("a.rast", 2)}, 1, NULL::double precision),
                            1)
                        FROM alpha_input a
                    )
                    WHEN ST_NumBands(i.rast) IN (1, 2) THEN (
                    WITH numeric_input AS MATERIALIZED (
                        SELECT {framedBand} AS rast
                    )
                    SELECT ST_AddBand(
                        ST_SetBandNoDataValue(
                            ST_MapAlgebra(n.rast, 1, '8BUI', '{grayExpression}', 0), 1, NULL::double precision),
                        ST_SetBandNoDataValue(
                            ST_MapAlgebra(n.rast, 1, '8BUI', '255', 0), 1, NULL::double precision), 1)
                    FROM numeric_input n
                ) ELSE {framedColor} END
                FROM display_input i WHERE i.rast IS NOT NULL
            )
            """;
    }

    private static string FormatStretchNumber(double value)
        => value.ToString("G17", CultureInfo.InvariantCulture);

    // ----- Band arithmetic execution (renderingRule BandArithmetic) -----------
    // Collapses two selected source bands into a single analytic band using a vetted,
    // hardcoded ST_MapAlgebra formula selected by RasterBandArithmeticMethod. The only
    // caller-influenced tokens are the two band ordinals, which are validated > 0 and
    // formatted with InvariantCulture; the per-pixel formula text is a compile-time
    // constant, so this stays injection-safe (matching the stretch/colormap convention).

    internal static string BuildBandArithmeticExpression(string baseExpr, RasterBandArithmetic ba)
    {
        if (ba.VisibleBand <= 0 || ba.InfraredBand <= 0)
        {
            throw new ArgumentException("Band arithmetic band numbers must be positive.", nameof(ba));
        }

        var a = ba.InfraredBand.ToString(CultureInfo.InvariantCulture);
        var b = ba.VisibleBand.ToString(CultureInfo.InvariantCulture);

        // The formula text is a compile-time constant; only the band ordinals vary.
        // [rast1.val] is the first operand band (InfraredBand), [rast2.val] the second
        // (VisibleBand). The two-band normalized-difference indices share the
        // (a - b) / (a + b) shape with a zero-denominator guard; SAVI adds the canonical
        // soil-brightness factor L = 0.5.
        var formula = ba.Method switch
        {
            // NDVI = (NIR - VIS) / (NIR + VIS)
            RasterBandArithmeticMethod.Ndvi =>
                "([rast1.val] - [rast2.val]) / NULLIF(([rast1.val] + [rast2.val]), 0)",

            // NDWI (McFeeters) = (GREEN - NIR) / (GREEN + NIR); operand a = GREEN, b = NIR.
            RasterBandArithmeticMethod.Ndwi =>
                "([rast1.val] - [rast2.val]) / NULLIF(([rast1.val] + [rast2.val]), 0)",

            // SAVI = ((NIR - VIS) * 1.5) / (NIR + VIS + 0.5); operand a = NIR, b = VIS.
            RasterBandArithmeticMethod.Savi =>
                "(([rast1.val] - [rast2.val]) * 1.5) / NULLIF(([rast1.val] + [rast2.val] + 0.5), 0)",

            _ => throw new ArgumentException(
                $"Unsupported band arithmetic method: {ba.Method}", nameof(ba)),
        };

        return $"ST_MapAlgebra({baseExpr}, {a}, {baseExpr}, {b}, '{formula}', '32BF', 'INTERSECTION', NULL, NULL)";
    }

    // ----- Inline terrain execution (renderingRule Hillshade/Slope/Aspect) -----
    // Composes a non-persisting PostGIS surface function over a single elevation band. Unlike
    // band arithmetic (a per-pixel ST_MapAlgebra), terrain functions read a 3x3 neighbourhood,
    // so they use ST_HillShade/ST_Slope/ST_Aspect directly. The PostGIS function name and the
    // band ordinal/units are compile-time constants; the only varying tokens are the numeric
    // azimuth/altitude/z-factor, which are validated finite and formatted with InvariantCulture,
    // so this stays injection-safe (matching the stretch/colormap/band-math convention).

    internal static string BuildTerrainExpression(string baseExpr, RasterTerrainFunction terrain)
    {
        if (terrain.Band <= 0)
        {
            throw new ArgumentException("Terrain band number must be positive.", nameof(terrain));
        }

        if (!double.IsFinite(terrain.ZFactor) || terrain.ZFactor <= 0)
        {
            throw new ArgumentException("Terrain z-factor must be a finite number greater than zero.", nameof(terrain));
        }

        var band = terrain.Band.ToString(CultureInfo.InvariantCulture);
        var zFactor = FormatStretchNumber(terrain.ZFactor);

        switch (terrain.Method)
        {
            case RasterTerrainMethod.Hillshade:
                if (!double.IsFinite(terrain.AzimuthDegrees) || terrain.AzimuthDegrees < 0 || terrain.AzimuthDegrees > 360)
                {
                    throw new ArgumentException("Terrain azimuth must be between 0 and 360 degrees.", nameof(terrain));
                }

                if (!double.IsFinite(terrain.AltitudeDegrees) || terrain.AltitudeDegrees < 0 || terrain.AltitudeDegrees > 90)
                {
                    throw new ArgumentException("Terrain altitude must be between 0 and 90 degrees.", nameof(terrain));
                }

                var azimuth = FormatStretchNumber(terrain.AzimuthDegrees);
                var altitude = FormatStretchNumber(terrain.AltitudeDegrees);
                return $"ST_HillShade({baseExpr}, {band}, '32BF', {azimuth}, {altitude}, 255, {zFactor}, FALSE)";

            case RasterTerrainMethod.Slope:
                return $"ST_Slope({baseExpr}, {band}, '32BF', 'DEGREES', {zFactor}, FALSE)";

            case RasterTerrainMethod.Aspect:
                return $"ST_Aspect({baseExpr}, {band}, '32BF', 'DEGREES', FALSE)";

            default:
                throw new ArgumentException($"Unsupported terrain method: {terrain.Method}", nameof(terrain));
        }
    }

    // Persisted statistics describe the source pixels, not a band that band arithmetic or a
    // terrain function (NDVI, hillshade, slope, aspect) has reshaped. Such a band is stretched
    // only by an explicit range.
    internal static bool CanResolveStretchBounds(
        RasterStretch stretch,
        RasterBandArithmetic? bandArithmetic,
        RasterTerrainFunction? terrain)
        => (bandArithmetic is null && terrain is null)
            || (stretch.StatisticsMin is not null && stretch.StatisticsMax is not null);

    // ----- On-the-fly overview selection for dynamic tile generation ----------
    // Low-zoom raster tiles cover a huge ground area at coarse resolution (a z=0 tile
    // is one 256px image of the whole web-mercator world). Resampling the full-resolution
    // source straight onto that tiny grid forces PostGIS to read every source pixel even
    // though almost all of them collapse into a single output pixel. To avoid that, we
    // first reduce an EPSG:3857 source to a grid near the tile's own ground resolution, then let
    // the precise reference-grid transform register that reduced grid onto the
    // 256x256 tile envelope. At native-or-finer zoom this is a strict no-op so high-zoom
    // tiles keep reading the full-resolution raster unchanged.

    internal const double WebMercatorWorldSpanMeters = 40075016.686;

    internal const int OverviewMaxZoom = 22;

    internal static string BuildOverviewSourceExpression(int level, string rasterToken = "raster")
    {
        // At native-or-finer zoom there is nothing to reduce: emit the bare column so the
        // high-zoom tile query is byte-for-byte the full-resolution path.
        if (level >= OverviewMaxZoom)
        {
            return rasterToken;
        }

        var metresPerPixel = TileGroundResolutionMeters(level);
        var mpp = metresPerPixel.ToString("G17", CultureInfo.InvariantCulture);

        // Reduce only a source already in the tile CRS. Transforming another CRS here would
        // discard cells before the final tile reference grid can govern reprojection.
        return
            $"CASE WHEN ST_SRID({rasterToken}) = 3857 THEN ST_Rescale({rasterToken}, " +
            $"GREATEST(abs(ST_ScaleX({rasterToken})), {mpp}), " +
            $"-GREATEST(abs(ST_ScaleY({rasterToken})), {mpp}), " +
            $"'NearestNeighbor') ELSE {rasterToken} END";
    }

    internal static double TileGroundResolutionMeters(int level)
        => WebMercatorWorldSpanMeters / (256.0 * Math.Pow(2, level));

    internal static string ResolveResamplingAlgorithm(ResamplingAlgorithm resamplingAlgorithm)
    {
        var algorithm = resamplingAlgorithm switch
        {
            ResamplingAlgorithm.NearestNeighbor => "NearestNeighbor",
            ResamplingAlgorithm.Bilinear => "Bilinear",
            ResamplingAlgorithm.Bicubic => "Cubic",
            ResamplingAlgorithm.Lanczos => "Lanczos",
            _ => RasterProjectionSql.DefaultResamplingAlgorithm
        };
        return RasterProjectionSql.ValidateResamplingAlgorithm(algorithm);
    }

    // Match the source raster's scale signs so north-up rasters (ST_ScaleY < 0) stay
    // north-up instead of being flipped south-up by a positive @pixelH.
    internal static string BuildRescaleExpression(string rasterExpression, string algorithm)
    {
        var validated = RasterProjectionSql.ValidateResamplingAlgorithm(algorithm);
        return $"""
            (SELECT ST_Rescale(
                rescale_source.rast,
                CASE WHEN ST_ScaleX(rescale_source.rast) < 0 THEN -abs(@pixelW) ELSE abs(@pixelW) END,
                CASE WHEN ST_ScaleY(rescale_source.rast) > 0 THEN abs(@pixelH) ELSE -abs(@pixelH) END,
                '{validated}')
             FROM (SELECT {rasterExpression} AS rast OFFSET 0) rescale_source)
            """;
    }

    private static string ApplyExportSpatialTransforms(
        string rasterExpr,
        RasterQuery query,
        List<(string Name, object Value)> extraParams)
    {
        var hasOutputDimensions = query.OutputWidth is > 0 && query.OutputHeight is > 0;
        var frameClipExtent = ShouldFrameClipExtent(query, hasOutputDimensions);
        var algorithm = ResolveResamplingAlgorithm(query.ResamplingAlgorithm);

        if (!hasOutputDimensions && query.PixelSize is { } pixelSize)
        {
            rasterExpr = BuildRescaleExpression(rasterExpr, algorithm);
            extraParams.Add(("@pixelW", pixelSize.Width));
            extraParams.Add(("@pixelH", pixelSize.Height));
        }

        if (query.OutputSrid is > 0)
        {
            rasterExpr = frameClipExtent
                ? rasterExpr
                : RasterProjectionSql.TransformIfNeeded(rasterExpr, "@outputSrid", algorithm);
            extraParams.Add(("@outputSrid", query.OutputSrid.Value));
        }

        if (hasOutputDimensions)
        {
            rasterExpr = frameClipExtent
                ? rasterExpr
                : RasterProjectionSql.ResizePreservingGrid(rasterExpr, ("@outputWidth", "@outputHeight"), algorithm);
            extraParams.Add(("@outputWidth", query.OutputWidth!.Value));
            extraParams.Add(("@outputHeight", query.OutputHeight!.Value));
        }

        return rasterExpr;
    }

    // ----- Clip-extent framing (export bbox contract) --------
    // ST_Clip+ST_Resize, and ST_Transform/ST_Resample onto a reference grid, all keep the SOURCE
    // extent, so a bbox reaching past the raster would come back as the bbox-raster intersection
    // stretched to the requested size while clients paint it across the whole bbox.
    // The frame CTEs build an OutputWidth x OutputHeight grid spanning the clip envelope in the
    // output SRID, warp the pipeline output onto it with one grid-aligned ST_Transform, and delegate
    // framing to RasterGridFrameSql.FrameAlignedRaster so bands without a declared NoData value
    // preserve NoData IS NULL (keeping valid 0 pixels intact).

    private static bool ShouldFrameClipExtent(RasterQuery query, bool hasOutputDimensions)
        => query.CoverClipExtent && hasOutputDimensions && query.ClipRegion is { Inverted: false };

    internal static string BuildClipExtentFrameCtes(string sourceCte, RasterClipRegion clip, int? outputSrid, string algorithm)
    {
        var validated = RasterProjectionSql.ValidateResamplingAlgorithm(algorithm);
        var sourceSrid = $"ST_SRID({sourceCte}.rast)";
        var targetSrid = outputSrid is > 0 ? "@outputSrid" : clip.Srid is > 0 ? "@clipSrid" : sourceSrid;
        var envelopeGeom = clip.Srid is > 0
            ? "ST_GeomFromWKB(@clipGeom, @clipSrid)"
            : $"ST_GeomFromWKB(@clipGeom, {sourceSrid})";

        return $"""
            ,
            frame_bounds AS (
                SELECT ST_Envelope(ST_Transform({envelopeGeom}, {targetSrid})) AS geom,
                       {targetSrid} AS srid
                FROM {sourceCte}
                WHERE NOT ST_IsEmpty({sourceCte}.rast)
            ),
            frame_grid AS (
                SELECT ST_MakeEmptyRaster(
                    @outputWidth, @outputHeight,
                    ST_XMin(fb.geom), ST_YMax(fb.geom),
                    (ST_XMax(fb.geom) - ST_XMin(fb.geom)) / @outputWidth::double precision,
                    -((ST_YMax(fb.geom) - ST_YMin(fb.geom)) / @outputHeight::double precision),
                    0.0, 0.0, fb.srid) AS rast
                FROM frame_bounds fb
            ),
            {BuildAlignedFrameCtes(sourceCte, validated)}
            """;
    }

    private static string BuildAlignedFrameCtes(string sourceCte, string validated)
    {
        return $"""
            frame_data AS MATERIALIZED (
                SELECT CASE WHEN ST_SRID(s.rast) = ST_SRID(g.rast)
                                 AND ST_ScaleX(s.rast) > 0 AND ST_ScaleY(s.rast) < 0
                                 AND ST_SkewX(s.rast) = 0 AND ST_SkewY(s.rast) = 0
                                 AND ST_SameAlignment(s.rast, g.rast)
                            THEN s.rast
                            ELSE ST_Transform(s.rast, g.rast, '{validated}') END AS rast
                FROM {sourceCte} s, frame_grid g
                WHERE s.rast IS NOT NULL
            ),
            transformed AS (
                SELECT {RasterGridFrameSql.FrameAlignedRaster("d.rast", "g.rast")} AS rast
                FROM frame_data d, frame_grid g
                WHERE d.rast IS NOT NULL
            )
            """;
    }

    // ----- Clip execution (export bbox + renderingRule Clip raster function) ---
    // Builds the ST_Clip wrapper for a clip region, reprojecting the clip geometry into the
    // raster SRID when a source SRID is supplied. When the region is inverted (GSR Clip
    // ClippingType=1, "keep outside"), the raster is clipped to the difference between its own
    // envelope and the clip geometry so pixels inside the geometry are removed and everything
    // outside is preserved. The geometry parameters are bound by the caller via
    // <paramref name="geomParam"/>/<paramref name="sridParam"/> so this stays injection-safe.

    private static string BuildClipExpression(
        string rasterExpr,
        RasterClipRegion clip,
        string rasterColumnExpr,
        string geomParam,
        string sridParam,
        List<(string Name, object Value)> extraParams,
        bool keepEdgePixels = false)
    {
        var sridExpr = $"ST_SRID({rasterColumnExpr})";
        string clipGeom;
        if (clip.Srid is > 0)
        {
            clipGeom = $"ST_Transform(ST_GeomFromWKB({geomParam}, {sridParam}), {sridExpr})";
            extraParams.Add((sridParam, clip.Srid!.Value));
        }
        else
        {
            clipGeom = $"ST_GeomFromWKB({geomParam}, {sridExpr})";
        }

        extraParams.Add((geomParam, clip.Geometry));

        // Inverted clip ("keep outside"): mask to the raster envelope minus the clip geometry.
        // ST_Clip keeps only pixels whose centre lies inside the mask, so a pixel that the clip edge
        // cuts through is dropped. When the caller frames the result onto the clip envelope itself
        // (keepEdgePixels), the mask is grown by one source pixel so those edge pixels still feed the
        // frame; the frame crops the output back to the exact envelope. Expand each world axis by
        // the projections of both pixel vectors: their lengths alone under-pad rotated rasters.
        var maskGeom = clip.Inverted
            ? $"ST_Difference(ST_Envelope({rasterColumnExpr}), {clipGeom})"
            : keepEdgePixels
                ? $"ST_Expand({clipGeom}, abs(ST_ScaleX({rasterColumnExpr})) + abs(ST_SkewX({rasterColumnExpr})), abs(ST_ScaleY({rasterColumnExpr})) + abs(ST_SkewY({rasterColumnExpr})))"
                : clipGeom;

        return $"ST_Clip({rasterExpr}, {maskGeom})";
    }

    // ----- renderingRule execution for identify ------------------------------
    // Reuses the export pipeline's clip/stretch/colormap expression builders so the value
    // sampled at an identify point matches what exportImage would encode at the same pixel.

    private static async Task<string> BuildIdentifyRenderingExpressionAsync(
        RasterIdentifyRendering rendering,
        string rasterColumnExpr,
        Func<RasterStretch, Task<IReadOnlyList<StretchBounds>?>> resolveStretchBounds,
        List<(string Name, object Value)> extraParams,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rasterExpr = rasterColumnExpr;

        if (rendering.Clip is { } clip)
        {
            rasterExpr = BuildClipExpression(
                rasterExpr, clip, rasterColumnExpr, "@identifyClipGeom", "@identifyClipSrid", extraParams);
        }

        if (rendering.Bands is { Length: > 0 } bands)
        {
            rasterExpr = SelectIdentifyBands(rasterExpr, bands, extraParams);
        }

        // Band arithmetic / terrain reshape the band(s) before the stretch so the sampled value
        // matches the rendered output (identify parity).
        if (rendering.BandArithmetic is { } bandArithmetic)
        {
            rasterExpr = BuildBandArithmeticExpression(rasterExpr, bandArithmetic);
        }

        if (rendering.Terrain is { } terrain)
        {
            rasterExpr = BuildTerrainExpression(rasterExpr, terrain);
        }

        if (rendering.Stretch is { } stretch && CanResolveStretchBounds(stretch, rendering.BandArithmetic, rendering.Terrain))
        {
            var bounds = await resolveStretchBounds(stretch).ConfigureAwait(false);
            if (bounds is { Count: > 0 })
            {
                rasterExpr = BuildStretchedRasterExpression(rasterExpr, bounds);
            }
        }

        if (rendering.Colormap is { Entries.Count: > 0 } colormap)
        {
            rasterExpr = BuildColormapExpression(rasterExpr, colormap);
        }

        return rasterExpr;
    }

    private static string SelectIdentifyBands(
        string rasterExpr, int[] bands, List<(string Name, object Value)> extraParams)
    {
        extraParams.Add(("@identifyBands", bands));
        return $"ST_Band({rasterExpr}, @identifyBands)";
    }

    // ----- renderingRule execution for computeStatisticsHistograms -----------
    // Wraps a (possibly AOI-clipped) base raster expression in the renderingRule chain
    // (renderingRule Clip -> stretch -> colormap) so per-band statistics/histograms are
    // computed over the rendered pixels, matching the value exportImage/identify would encode.
    // Uses render-scoped parameter names so the renderingRule's own Clip does not collide with
    // the AOI clip parameters (@clipGeom/@clipSrid) the clipped-stats CTE already binds.

    private static async Task<string> BuildRenderedStatsExpressionAsync(
        RasterIdentifyRendering rendering,
        string baseExpr,
        string rasterColumnExpr,
        Func<RasterStretch, Task<IReadOnlyList<StretchBounds>?>> resolveStretchBounds,
        List<(string Name, object Value)> extraParams,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rasterExpr = baseExpr;

        if (rendering.Clip is { } clip)
        {
            rasterExpr = BuildClipExpression(
                rasterExpr, clip, rasterColumnExpr, "@renderClipGeom", "@renderClipSrid", extraParams);
        }

        if (rendering.Stretch is { } stretch)
        {
            var bounds = await resolveStretchBounds(stretch).ConfigureAwait(false);
            if (bounds is { Count: > 0 })
            {
                rasterExpr = BuildStretchedRasterExpression(rasterExpr, bounds);
            }
        }

        if (rendering.Colormap is { Entries.Count: > 0 } colormap)
        {
            rasterExpr = BuildColormapExpression(rasterExpr, colormap);
        }

        return rasterExpr;
    }

    private static void AddRenderingParameters(DbCommand command, List<(string Name, object Value)> renderingParameters)
    {
        foreach (var (name, value) in renderingParameters)
        {
            AddParameter(command, name, value);
        }
    }

    private async Task<RasterStatistics[]> GetRenderedStatisticsAsync(
        int layerId,
        long rasterId,
        int[]? bands,
        RasterIdentifyRendering rendering,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var renderExtraParams = new List<(string Name, object Value)>();
        var rasterExpr = await BuildRenderedStatsExpressionAsync(
            rendering, "stats_source.pixels", "stats_source.pixels",
            stretch => ResolveStretchBoundsAsync(connection, stretch, layerId, rasterId, null, cancellationToken),
            renderExtraParams, cancellationToken).ConfigureAwait(false);

        var rastCte = $"""
            SELECT {rasterExpr} AS rast
            FROM {_rasterDataTable} rd,
                 LATERAL (SELECT {_blocks.All("rd")} AS pixels) AS stats_source
            WHERE rd.layer_id = @layerId AND rd.id = @rasterId
            """;
        return await ComputeClippedStatisticsAsync(
            connection,
            rastCte,
            bands,
            command =>
            {
                AddParameter(command, "@layerId", layerId);
                AddParameter(command, "@rasterId", rasterId);
                if (bands is { Length: > 0 })
                {
                    AddParameter(command, "@bands", bands);
                }

                AddRenderingParameters(command, renderExtraParams);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterHistogram[]> GetRenderedHistogramsAsync(
        int layerId,
        long rasterId,
        int[]? bands,
        int binCount,
        RasterIdentifyRendering rendering,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var renderExtraParams = new List<(string Name, object Value)>();
        var rasterExpr = await BuildRenderedStatsExpressionAsync(
            rendering, "stats_source.pixels", "stats_source.pixels",
            stretch => ResolveStretchBoundsAsync(connection, stretch, layerId, rasterId, null, cancellationToken),
            renderExtraParams, cancellationToken).ConfigureAwait(false);

        var rastCte = $"""
            SELECT {rasterExpr} AS rast
            FROM {_rasterDataTable} rd,
                 LATERAL (SELECT {_blocks.All("rd")} AS pixels) AS stats_source
            WHERE rd.layer_id = @layerId AND rd.id = @rasterId
            """;
        return await ComputeClippedHistogramsAsync(
            connection,
            rastCte,
            bands,
            binCount,
            command =>
            {
                AddParameter(command, "@layerId", layerId);
                AddParameter(command, "@rasterId", rasterId);
                AddRenderingParameters(command, renderExtraParams);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterStatistics[]> GetRenderedMosaicStatisticsAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        int[]? bands,
        RasterIdentifyRendering rendering,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (rastCte, renderExtraParams) = await BuildRenderedMosaicCteAsync(
            connection,
            new RenderedMosaicCteRequest
            {
                LayerId = layerId,
                RasterIds = rasterIds,
                MergeStrategy = mergeStrategy,
                Rendering = rendering
            },
            cancellationToken).ConfigureAwait(false);

        return await ComputeClippedStatisticsAsync(
            connection,
            rastCte,
            bands,
            command =>
            {
                AddParameter(command, "@layerId", layerId);
                AddParameter(command, "@rasterIds", rasterIds);
                if (bands is { Length: > 0 })
                {
                    AddParameter(command, "@bands", bands);
                }

                AddRenderingParameters(command, renderExtraParams);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterHistogram[]> GetRenderedMosaicHistogramsAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        int[]? bands,
        int binCount,
        RasterIdentifyRendering rendering,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (rastCte, renderExtraParams) = await BuildRenderedMosaicCteAsync(
            connection,
            new RenderedMosaicCteRequest
            {
                LayerId = layerId,
                RasterIds = rasterIds,
                MergeStrategy = mergeStrategy,
                Rendering = rendering
            },
            cancellationToken).ConfigureAwait(false);

        return await ComputeClippedHistogramsAsync(
            connection,
            rastCte,
            bands,
            binCount,
            command =>
            {
                AddParameter(command, "@layerId", layerId);
                AddParameter(command, "@rasterIds", rasterIds);
                AddRenderingParameters(command, renderExtraParams);
            },
            cancellationToken).ConfigureAwait(false);
    }

    // ----- Pseudocolour colormap execution (renderingRule Colormap) -----------
    // Maps single-band pixel values to an RGBA image via PostGIS ST_ColorMap,
    // interpolating between the supplied colour stops.

    internal static string BuildColormapText(RasterColormap colormap)
    {
        var builder = new System.Text.StringBuilder(colormap.Entries.Count * 24);
        foreach (var entry in colormap.Entries.OrderByDescending(static e => e.Value))
        {
            builder
                .Append(FormatStretchNumber(entry.Value)).Append(' ')
                .Append(entry.Red.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(entry.Green.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(entry.Blue.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(entry.Alpha.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return builder.ToString();
    }

    internal static string BuildColormapExpression(string baseExpr, RasterColormap colormap)
        => $"ST_ColorMap({baseExpr}, 1, '{BuildColormapText(colormap)}', 'INTERPOLATE')";

    internal static IReadOnlyList<StretchBounds> BuildStretchBounds(
        RasterStretch stretch,
        RasterStatistics[] stats,
        RasterHistogram[]? histograms)
    {
        var bounds = new StretchBounds[stats.Length];
        for (var i = 0; i < stats.Length; i++)
        {
            var histogram = histograms is { Length: > 0 } && i < histograms.Length
                ? histograms[i]
                : (RasterHistogram?)null;
            bounds[i] = ResolveStretchBounds(stretch, i, stats[i], histogram);
        }

        return bounds;
    }

    internal static StretchBounds ResolveStretchBounds(
        RasterStretch stretch,
        int bandIndex,
        RasterStatistics stat,
        RasterHistogram? histogram)
    {
        // Explicit statistics on the rule win when present for this band.
        if (stretch.StatisticsMin is { } explicitMin && stretch.StatisticsMax is { } explicitMax &&
            bandIndex < explicitMin.Length && bandIndex < explicitMax.Length)
        {
            return NormalizeBounds(explicitMin[bandIndex], explicitMax[bandIndex]);
        }

        var min = stat.MinValue;
        var max = stat.MaxValue;

        switch (stretch.StretchType)
        {
            case RasterStretchType.StandardDeviation:
                {
                    var mean = stat.MeanValue ?? ((min ?? 0) + (max ?? 255)) / 2.0;
                    var sd = stat.StandardDeviation ?? 0;
                    var lo = mean - (stretch.NumberOfStandardDeviations * sd);
                    var hi = mean + (stretch.NumberOfStandardDeviations * sd);
                    if (min is { } mn)
                    {
                        lo = Math.Max(lo, mn);
                    }

                    if (max is { } mx)
                    {
                        hi = Math.Min(hi, mx);
                    }

                    return NormalizeBounds(lo, hi);
                }

            case RasterStretchType.PercentClip when histogram is { } h && h.BinCount > 0 && h.Counts.Length > 0:
                {
                    var lo = PercentileFromLow(h, stretch.MinPercent);
                    var hi = PercentileFromHigh(h, stretch.MaxPercent);
                    return NormalizeBounds(lo, hi);
                }

            // MinMax, or PercentClip without a usable histogram, fall back to min/max.
            default:
                return NormalizeBounds(min ?? 0, max ?? 255);
        }
    }

    private static double PercentileFromLow(RasterHistogram histogram, double percent)
    {
        var total = SumCounts(histogram.Counts);
        if (total <= 0)
        {
            return histogram.Min;
        }

        var target = total * (percent / 100.0);
        var binWidth = (histogram.Max - histogram.Min) / histogram.BinCount;
        double cumulative = 0;
        for (var i = 0; i < histogram.Counts.Length; i++)
        {
            cumulative += histogram.Counts[i];
            if (cumulative >= target)
            {
                return histogram.Min + (i * binWidth);
            }
        }

        return histogram.Max;
    }

    private static double PercentileFromHigh(RasterHistogram histogram, double percent)
    {
        var total = SumCounts(histogram.Counts);
        if (total <= 0)
        {
            return histogram.Max;
        }

        var target = total * (percent / 100.0);
        var binWidth = (histogram.Max - histogram.Min) / histogram.BinCount;
        double cumulative = 0;
        for (var i = histogram.Counts.Length - 1; i >= 0; i--)
        {
            cumulative += histogram.Counts[i];
            if (cumulative >= target)
            {
                return histogram.Min + ((i + 1) * binWidth);
            }
        }

        return histogram.Min;
    }

    private static double SumCounts(long[] counts)
    {
        double total = 0;
        foreach (var count in counts)
        {
            total += count;
        }

        return total;
    }

    private static StretchBounds NormalizeBounds(double lo, double hi)
    {
        if (!double.IsFinite(lo) || !double.IsFinite(hi))
        {
            return new StretchBounds(0, 255);
        }

        if (hi <= lo)
        {
            hi = lo + 1;
        }

        return new StretchBounds(lo, hi);
    }

    private async Task<IReadOnlyList<StretchBounds>?> ResolveStretchBoundsAsync(
        DbConnection connection,
        RasterStretch stretch,
        int layerId,
        long rasterId,
        int[]? bands,
        CancellationToken cancellationToken)
    {
        var stats = await GetStatisticsOnConnectionAsync(connection, layerId, rasterId, bands, cancellationToken).ConfigureAwait(false);
        if (stats.Length == 0)
        {
            return null;
        }

        var histograms = await ResolveStretchHistogramsAsync(
            stretch,
            () => GetHistogramsOnConnectionAsync(connection, layerId, rasterId, bands, StretchHistogramBins, cancellationToken)).ConfigureAwait(false);
        return BuildStretchBounds(stretch, stats, histograms);
    }

    private static async Task<RasterHistogram[]?> ResolveStretchHistogramsAsync(
        RasterStretch stretch,
        Func<Task<RasterHistogram[]>> histogramFactory)
    {
        var needsHistogram = stretch.StretchType == RasterStretchType.PercentClip &&
            (stretch.StatisticsMin is null || stretch.StatisticsMax is null);
        return needsHistogram ? await histogramFactory().ConfigureAwait(false) : null;
    }

    // Dynamic tiles carry no per-request renderingRule, so non-8-bit source rasters
    // (elevation, analytic, float reflectance) would otherwise render near-black.
    // Apply an automatic MinMax stretch only when the band statistics fall outside
    // the 8-bit display range, leaving display-ready 8-bit rasters untouched.
    internal static IReadOnlyList<StretchBounds>? BuildAutoTileStretchBounds(RasterStatistics[] stats)
    {
        if (stats.Length == 0 || !RequiresAutoTileStretch(stats))
        {
            return null;
        }

        return BuildStretchBounds(new RasterStretch { StretchType = RasterStretchType.MinMax }, stats, null);
    }

    private static bool RequiresAutoTileStretch(RasterStatistics[] stats)
        => stats.Any(static s => (s.MinValue is { } min && min < 0) || (s.MaxValue is { } max && max > 255));

    private const int StretchHistogramBins = 256;

    public async Task<RasterResult> ExportMosaicAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        RasterQuery query,
        RasterMosaicOrdering ordering = RasterMosaicOrdering.AcquisitionNewest,
        RasterMosaicAttributeSort? attributeSort = null,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return new RasterResult
            {
                Data = Array.Empty<byte>(),
                ContentType = query.OutputFormat.ToContentType(),
                Width = query.OutputWidth ?? 0,
                Height = query.OutputHeight ?? 0
            };
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var formatName = query.OutputFormat.ToGdalDriverName();
        if (query.OutputFormat != RasterFormat.Raw && !_allowedOutputFormats.Contains(formatName))
        {
            throw new ArgumentException($"Unsupported GDAL driver name: {formatName}");
        }

        const string sourcePixels = MosaicSourcePixels;
        var sourceRasterExpr = sourcePixels;
        var postMergeRasterExpr = "rast";
        var extraParams = new List<(string Name, object Value)>
        {
            ("@layerId", layerId),
            ("@rasterIds", rasterIds)
        };

        // Select/order source bands before union, matching the single-raster export path.
        // Keeping selection in the canonical expression also preserves NoData per band.
        if (query.Bands is { Length: > 0 } bands)
        {
            if (bands.Any(static band => band <= 0))
            {
                throw new ArgumentException("Raster band numbers must be positive.", nameof(query));
            }

            sourceRasterExpr = $"ST_Band({sourcePixels}, @bands)";
            extraParams.Add(("@bands", bands));
        }
        else if (ShouldCapDisplayBands(query))
        {
            sourceRasterExpr = BuildDisplayBandCapExpression(
                sourceRasterExpr, FourthBandAlphaSql(query.OutputFormat, "id = ANY(@rasterIds)"));
        }

        // Covering the clip envelope (GSR exportImage bbox) replaces the in-place
        // reprojection and resize with the frame CTEs, exactly as on the single-raster path.
        var hasOutputDimensions = query.OutputWidth is > 0 && query.OutputHeight is > 0;
        var frameClipExtent = ShouldFrameClipExtent(query, hasOutputDimensions);

        if (query.ClipRegion is { } clip)
        {
            sourceRasterExpr = BuildClipExpression(
                sourceRasterExpr, clip, sourcePixels, "@clipGeom", "@clipSrid", extraParams, keepEdgePixels: frameClipExtent);
        }

        // Second clip from a renderingRule Clip raster function (area-of-interest mask).
        if (query.RenderingClip is { } renderClip)
        {
            sourceRasterExpr = BuildClipExpression(sourceRasterExpr, renderClip, sourcePixels, "@renderClipGeom", "@renderClipSrid", extraParams);
        }

        // Apply band arithmetic (renderingRule BandArithmetic) on the merged mosaic, collapsing
        // two bands into a single analytic band (e.g. NDVI) before the stretch â€” previously the
        // mosaic path silently ignored band-math renderingRules.
        if (query.BandArithmetic is { } mosaicBandArithmetic)
        {
            postMergeRasterExpr = BuildBandArithmeticExpression(postMergeRasterExpr, mosaicBandArithmetic);
        }

        // Apply an inline terrain function (renderingRule Hillshade/Slope/Aspect) over the merged
        // elevation band. Mutually exclusive with band arithmetic (validated by the planner).
        if (query.Terrain is { } mosaicTerrain)
        {
            postMergeRasterExpr = BuildTerrainExpression(postMergeRasterExpr, mosaicTerrain);
        }

        // Apply display stretch (renderingRule Stretch) on the merged mosaic bands.
        if (query.Stretch is { } stretch && CanResolveStretchBounds(stretch, query.BandArithmetic, query.Terrain))
        {
            var stretchBounds = await ResolveMosaicStretchBoundsAsync(
                connection,
                new MosaicStretchBoundsRequest
                {
                    Stretch = stretch,
                    LayerId = layerId,
                    RasterIds = rasterIds,
                    MergeStrategy = mergeStrategy,
                    Bands = query.Bands
                },
                cancellationToken).ConfigureAwait(false);
            if (ShouldCapDisplayBands(query))
            {
                stretchBounds = CapDisplayStretchBounds(stretchBounds, query.OutputFormat);
            }

            if (stretchBounds is { Count: > 0 })
            {
                postMergeRasterExpr = BuildStretchedDisplayExpression(postMergeRasterExpr, stretchBounds);
            }
        }

        if (IsUnrenderedPicture(query))
        {
            postMergeRasterExpr = await ApplyDefaultDisplayStretchAsync(
                postMergeRasterExpr,
                new SourceRangeRequest { Connection = connection, LayerId = layerId, RasterIds = rasterIds, Bands = query.Bands },
                cancellationToken).ConfigureAwait(false);
        }

        // Apply pseudocolour colormap (renderingRule Colormap) to band 1.
        if (query.Colormap is { Entries.Count: > 0 } colormap)
        {
            postMergeRasterExpr = BuildColormapExpression(postMergeRasterExpr, colormap);
        }

        var resamplingAlgorithm = ResolveResamplingAlgorithm(query.ResamplingAlgorithm);
        postMergeRasterExpr = ApplyExportSpatialTransforms(postMergeRasterExpr, query, extraParams);

        var mosaicSourceCteName = frameClipExtent ? "frame_source" : "transformed";
        var mosaicFrameCtes = frameClipExtent
            ? BuildClipExtentFrameCtes(mosaicSourceCteName, query.ClipRegion!.Value, query.OutputSrid, resamplingAlgorithm)
            : string.Empty;

        var creationOptionsClause = "";
        var effectiveFormat = formatName;
        const int exportBlockSize = 512;
        if (formatName == "COG")
        {
            (effectiveFormat, creationOptionsClause) = await ResolveCogOptionsAsync(
                connection, blockSize: exportBlockSize,
                includeOverviewResampling: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            creationOptionsClause = BuildCreationOptionsClause(BuildExportCreationOptions(query, effectiveFormat));
        }

        // A clipped source keeps the same pixels, bounds and grid whether it is clipped from the
        // whole raster or from the blocks meeting the clip, so ordering and alignment are unchanged.
        var mosaicSource = BuildMosaicSourceSelect(
            new MosaicSourceRequest(sourceRasterExpr, BuildExportPixels(query), ordering) { AttributeSort = attributeSort });
        var mosaicAggregateExpr = CreateMosaicAggregateExpression(
            mergeStrategy,
            new RasterMosaicExpressionOptions
            {
                Ordering = ordering,
                AttributeSort = attributeSort,
                ResamplingAlgorithm = resamplingAlgorithm
            });

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH requested AS (
                SELECT unnest(@rasterIds) AS raster_id
            ),
            source AS (
                {mosaicSource}
            ),
            merged AS (
                SELECT {mosaicAggregateExpr} AS rast
                FROM source
                WHERE rast IS NOT NULL
            ),
            {mosaicSourceCteName} AS (
                SELECT {postMergeRasterExpr} AS rast
                FROM merged
                WHERE rast IS NOT NULL
            ){mosaicFrameCtes}
            SELECT {BuildExportDataExpression(query.OutputFormat, effectiveFormat, creationOptionsClause)} AS data,
                   ST_Width(rast) AS width,
                   ST_Height(rast) AS height,
                   ST_SRID(rast) AS srid,
                   ST_NumBands(rast) AS band_count,
                   ST_BandPixelType(rast, 1) AS pixel_type,
                   ST_XMin(ST_Envelope(rast)) AS xmin,
                   ST_YMin(ST_Envelope(rast)) AS ymin,
                   ST_XMax(ST_Envelope(rast)) AS xmax,
                   ST_YMax(ST_Envelope(rast)) AS ymax
            FROM transformed
            """;

        foreach (var (name, value) in extraParams)
        {
            AddParameter(command, name, value);
        }

        await using var reader = await ExecuteRasterExportReaderAsync(command, cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new RasterResult
            {
                Data = Array.Empty<byte>(),
                ContentType = query.OutputFormat.ToContentType(),
                Width = query.OutputWidth ?? 0,
                Height = query.OutputHeight ?? 0
            };
        }

        var dataOrd = reader.GetOrdinal("data");
        var widthOrd = reader.GetOrdinal("width");
        var heightOrd = reader.GetOrdinal("height");
        var sridOrd = reader.GetOrdinal("srid");
        var bandCountOrd = reader.GetOrdinal("band_count");
        var pixelTypeOrd = reader.GetOrdinal("pixel_type");

        var data = await ReadExportDataAsync(reader, dataOrd, cancellationToken).ConfigureAwait(false);
        if (query.OutputFormat == RasterFormat.Raw)
        {
            return PostgresRasterRawDecoder.Decode(data);
        }

        var width = await reader.IsDBNullAsync(widthOrd, cancellationToken).ConfigureAwait(false) ? query.OutputWidth ?? 0 : await reader.GetFieldValueAsync<int>(widthOrd, cancellationToken).ConfigureAwait(false);
        var height = await reader.IsDBNullAsync(heightOrd, cancellationToken).ConfigureAwait(false) ? query.OutputHeight ?? 0 : await reader.GetFieldValueAsync<int>(heightOrd, cancellationToken).ConfigureAwait(false);
        var srid = await reader.IsDBNullAsync(sridOrd, cancellationToken).ConfigureAwait(false) ? query.OutputSrid : await reader.GetFieldValueAsync<int>(sridOrd, cancellationToken).ConfigureAwait(false);
        var bandCount = await reader.IsDBNullAsync(bandCountOrd, cancellationToken).ConfigureAwait(false) ? 0 : await reader.GetFieldValueAsync<int>(bandCountOrd, cancellationToken).ConfigureAwait(false);
        var pixelType = await reader.IsDBNullAsync(pixelTypeOrd, cancellationToken).ConfigureAwait(false) ? null : await reader.GetFieldValueAsync<string>(pixelTypeOrd, cancellationToken).ConfigureAwait(false);

        return new RasterResult
        {
            Data = data,
            ContentType = query.OutputFormat.ToContentType(),
            Width = width,
            Height = height,
            Srid = srid,
            BandCount = bandCount,
            PixelType = pixelType,
            Extent = await ReadOptionalExtentAsync(reader, srid, cancellationToken).ConfigureAwait(false)
        };
    }

    public async Task<PixelValueResult> IdentifyAsync(int layerId, long rasterId, double x, double y, int? srid = null, RasterIdentifyRendering? rendering = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var rasterSrid = await ReadRasterSridAsync(connection, layerId, rasterId, cancellationToken).ConfigureAwait(false);
        if (rasterSrid is null)
        {
            return new PixelValueResult
            {
                X = x,
                Y = y,
                Srid = srid,
                BandValues = new Dictionary<int, object?>(),
                HasData = false
            };
        }

        // Raster selection reads a point without a spatial reference in the raster's own CRS, so sampling does too.
        var pointSrid = srid ?? rasterSrid.Value;
        var samplePoint = DatumSamplePointSql.Build(pointSrid, rasterSrid.Value);

        // When a renderingRule is supplied the sampled value reflects the rendered output
        // (clip mask -> display stretch -> colormap), matching the export pipeline, instead of
        // the raw source pixel. Without a rule the raw "raster" column is sampled (default
        // contract). Stretch bounds are resolved from the persisted band statistics here so the
        // sampled value matches what exportImage would encode at the same location.
        var extraParams = new List<(string Name, object Value)>();
        const string sourcePixels = "identify_source.pixels";
        var rasterExpr = sourcePixels;
        var sourceBandCount = "rd.band_count";
        if (rendering is { HasRendering: true } rule)
        {
            rasterExpr = await BuildIdentifyRenderingExpressionAsync(
                rule, sourcePixels,
                stretch => ResolveStretchBoundsAsync(connection, stretch, layerId, rasterId, rule.Bands, cancellationToken),
                extraParams, cancellationToken).ConfigureAwait(false);
            if (rule.Bands is { Length: > 0 } bands)
            {
                sourceBandCount = bands.Length.ToString(CultureInfo.InvariantCulture);
            }
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH rendered AS MATERIALIZED (
                SELECT {rasterExpr} AS rast, {sourceBandCount} AS source_band_count
                FROM {_rasterDataTable} rd,
                     LATERAL (SELECT {_blocks.NativeWindow("rd", samplePoint)} AS pixels) AS identify_source
                WHERE rd.layer_id = @layerId AND rd.id = @rasterId
            )
            SELECT band, val
            FROM rendered,
                 LATERAL generate_series(1, COALESCE(ST_NumBands(rast), source_band_count)) AS band,
                 LATERAL ST_Value(rast, band,
                    {samplePoint}
                 ) AS val
            ORDER BY band
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterId", rasterId);
        AddParameter(command, "@x", x);
        AddParameter(command, "@y", y);
        AddParameter(command, "@pointSrid", pointSrid);
        foreach (var (name, value) in extraParams)
        {
            AddParameter(command, name, value);
        }

        var bandValues = new Dictionary<int, object?>();
        var hasData = false;

        await using var reader = await ExecuteIdentifyReaderAsync(command, cancellationToken).ConfigureAwait(false);
        while (await ReadIdentifyRowAsync(reader, cancellationToken).ConfigureAwait(false))
        {
            var band = reader.GetInt32(0);
            var val = reader.IsDBNull(1) ? null : (object?)reader.GetDouble(1);
            bandValues[band] = val;
            if (val != null)
            {
                hasData = true;
            }
        }

        PostgresRasterLog.PixelValueIdentified(_logger, layerId, rasterId, x, y, hasData, bandValues.Count);

        return new PixelValueResult
        {
            X = x,
            Y = y,
            Srid = pointSrid,
            BandValues = bandValues,
            HasData = hasData
        };
    }

    private static string MixedSridSamplePoint(int? requestSrid, string rasterExpression)
        => requestSrid is null
            ? $"ST_SetSRID(ST_MakePoint(@x, @y), ST_SRID({rasterExpression}))"
            : $"ST_Transform(ST_SetSRID(ST_MakePoint(@x, @y), @pointSrid), ST_SRID({rasterExpression}))";

    public async Task<PixelValueResult> IdentifyMosaicAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        double x,
        double y,
        int? srid = null,
        RasterIdentifyRendering? rendering = null,
        RasterMosaicOrdering ordering = RasterMosaicOrdering.AcquisitionNewest,
        RasterMosaicAttributeSort? attributeSort = null,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return new PixelValueResult
            {
                X = x,
                Y = y,
                Srid = srid,
                BandValues = new Dictionary<int, object?>(),
                HasData = false,
                ContributingRasterIds = []
            };
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var rasterSrid = await ReadUniformRasterSridAsync(connection, layerId, rasterIds, cancellationToken)
            .ConfigureAwait(false);
        // As in raster selection, a point without a spatial reference is in each raster's own CRS.
        var pointSrid = srid ?? rasterSrid ?? 4326;
        var samplePoint = rasterSrid is int sharedSrid
            ? DatumSamplePointSql.Build(pointSrid, sharedSrid)
            : MixedSridSamplePoint(srid, "src");

        // Apply the renderingRule (clip -> stretch -> colormap) to the merged mosaic so the
        // sampled value matches the rendered mosaic export. Without a rule the merged raw
        // pixel values are returned (default contract).
        // Bands are selected on each source before the union, as on the mosaic export path, so
        // the merge and its contributors are resolved on the selected bands only.
        var extraParams = new List<(string Name, object Value)>();
        var sourceRasterExpr = rendering?.Bands is { Length: > 0 } selectedBands
            ? SelectIdentifyBands(MosaicSourcePixels, selectedBands, extraParams)
            : MosaicSourcePixels;
        var renderedExpr = "rast";
        if (rendering is { HasRendering: true } rule)
        {
            renderedExpr = await BuildIdentifyRenderingExpressionAsync(
                rule with { Bands = null }, "rast",
                stretch => ResolveMosaicStretchBoundsAsync(
                    connection,
                    new MosaicStretchBoundsRequest
                    {
                        Stretch = stretch,
                        LayerId = layerId,
                        RasterIds = rasterIds,
                        MergeStrategy = mergeStrategy,
                        Bands = rule.Bands
                    },
                    cancellationToken),
                extraParams, cancellationToken).ConfigureAwait(false);
        }

        // Resolve a contested pixel with the ordering exportImage renders for the same mosaic rule:
        // seamline clips, nadir/attribute projections and the ordered union are shared.
        var mosaicSource = BuildMosaicSourceSelect(
            new MosaicSourceRequest(sourceRasterExpr, _blocks.All("rd"), ordering) { AttributeSort = attributeSort });
        // The contributor probe uses the same point as the merged sample. Mixed raster SRIDs
        // transform onto each aligned raster; a uniform SRID reuses the merged sample point.
        var contributorPoint = rasterSrid is int
            ? samplePoint
            : MixedSridSamplePoint(srid, "candidate.aligned_rast");
        var contributorsSql = RasterMosaicSql.CreateIdentifyContributorArraySql(
            mergeStrategy, ordering, attributeSort, contributorPoint);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH requested AS (
                SELECT unnest(@rasterIds) AS raster_id
            ),
            source AS (
                {mosaicSource}
            ),
            merged AS (
                SELECT {CreateMosaicAggregateExpression(mergeStrategy, ordering, attributeSort)} AS rast
                FROM source
                WHERE rast IS NOT NULL
            ),
            rendered AS (
                SELECT {renderedExpr} AS rast, rast AS src
                FROM merged
                WHERE rast IS NOT NULL
            )
            SELECT band, val, contributors.ids
            FROM rendered
            CROSS JOIN (SELECT {contributorsSql} AS ids) AS contributors,
                 LATERAL generate_series(1, ST_NumBands(rast)) AS band,
                 LATERAL ST_Value(rast, band,
                    {samplePoint}
                 ) AS val
            WHERE rast IS NOT NULL
            ORDER BY band
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterIds", rasterIds);
        AddParameter(command, "@x", x);
        AddParameter(command, "@y", y);
        AddParameter(command, "@pointSrid", pointSrid);
        foreach (var (name, value) in extraParams)
        {
            AddParameter(command, name, value);
        }

        var bandValues = new Dictionary<int, object?>();
        var hasData = false;
        long[] contributing = [];

        await using var reader = await ExecuteIdentifyReaderAsync(command, cancellationToken).ConfigureAwait(false);
        while (await ReadIdentifyRowAsync(reader, cancellationToken).ConfigureAwait(false))
        {
            var band = reader.GetInt32(0);
            var val = reader.IsDBNull(1) ? null : (object?)reader.GetDouble(1);
            bandValues[band] = val;
            if (val != null)
            {
                hasData = true;
            }

            if (contributing.Length == 0 && !reader.IsDBNull(2))
            {
                contributing = reader.GetFieldValue<long[]>(2);
            }
        }

        return new PixelValueResult
        {
            X = x,
            Y = y,
            Srid = srid ?? rasterSrid,
            BandValues = bandValues,
            HasData = hasData,
            ContributingRasterIds = contributing
        };
    }

    public async Task<RasterResult?> GetImageTileAsync(int layerId, long rasterId, int level, int row, int col, RasterFormat format = RasterFormat.PNG, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Only admit provenance-bearing tiles. The payload hash also detects an old binary
        // overwriting tile_data without updating the sampling version on an existing row.
        await using var tileCommand = connection.CreateCommand();
        tileCommand.CommandText = $"""
            SELECT tile_data, content_type
            FROM {_rasterTilesTable}
            WHERE raster_data_id = @rasterId AND zoom_level = @level AND tile_x = @col AND tile_y = @row
              AND EXISTS (SELECT 1 FROM {_rasterDataTable} owner WHERE owner.id = @rasterId AND owner.layer_id = @layerId)
              AND {RasterTileProvenanceSql.AdmissionPredicate}
            """;
        AddParameter(tileCommand, "@rasterId", rasterId);
        AddParameter(tileCommand, "@layerId", layerId);
        AddParameter(tileCommand, "@level", level);
        AddParameter(tileCommand, "@col", col);
        AddParameter(tileCommand, "@row", row);
        AddParameter(tileCommand, "@rendererVersion", RasterCorrectedNearestSql.RendererVersion);

        await using (var tileReader = await tileCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await tileReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var tileDataOrd = tileReader.GetOrdinal("tile_data");
                var contentTypeOrd = tileReader.GetOrdinal("content_type");
                var tileData = (byte[])tileReader[tileDataOrd];
                var contentType = tileReader.GetString(contentTypeOrd);
                // Old cache rows can contain source-sized images despite advertising 256x256.
                // The importer writes PNG; regenerate any legacy crop or mismatched format.
                if (format == RasterFormat.PNG && contentType == "image/png"
                    && tileData.Length >= 24
                    && BinaryPrimitives.ReadUInt64BigEndian(tileData.AsSpan(0, 8)) == 0x89504E470D0A1A0AUL
                    && BinaryPrimitives.ReadInt32BigEndian(tileData.AsSpan(16, 4)) == 256
                    && BinaryPrimitives.ReadInt32BigEndian(tileData.AsSpan(20, 4)) == 256)
                {
                    PostgresRasterLog.TileGenerated(_logger, layerId, rasterId, level, row, col, tileData.Length);
                    return new RasterResult
                    {
                        Data = tileData,
                        ContentType = contentType,
                        Width = 256,
                        Height = 256,
                        Srid = 3857
                    };
                }
            }
        }

        // Dynamic tile generation via PostGIS
        var formatName = format.ToGdalDriverName();
        if (!_allowedOutputFormats.Contains(formatName))
        {
            throw new ArgumentException($"Unsupported GDAL driver name: {formatName}");
        }

        // Require writable native COG support on this connection, as ExportImageAsync does.
        var effectiveTileFormat = formatName;
        var tileCreationOptions = "";
        if (formatName == "COG")
        {
            (effectiveTileFormat, tileCreationOptions) = await ResolveCogOptionsAsync(
                connection, blockSize: 256,
                includeOverviewResampling: false, cancellationToken).ConfigureAwait(false);
        }

        var tileStats = await GetStatisticsOnConnectionAsync(connection, layerId, rasterId, bands: null, cancellationToken).ConfigureAwait(false);
        var tileStretchBounds = BuildAutoTileStretchBounds(tileStats);

        await using var dynCommand = connection.CreateCommand();
        dynCommand.CommandText = BuildImageTileCommandText(new ImageTileCommand(WebMercatorTileCtes, format, tileStretchBounds)
        {
            TileFormat = effectiveTileFormat,
            TileCreationOptions = tileCreationOptions
        });

        AddParameter(dynCommand, "@layerId", layerId);
        AddParameter(dynCommand, "@rasterId", rasterId);
        AddParameter(dynCommand, "@level", level);
        AddParameter(dynCommand, "@col", col);
        AddParameter(dynCommand, "@row", row);

        var result = await RasterTileExecution.ExecuteScalarAsync(dynCommand, cancellationToken).ConfigureAwait(false);
        if (result is not byte[] data || data.Length == 0)
        {
            return null;
        }

        PostgresRasterLog.TileGenerated(_logger, layerId, rasterId, level, row, col, data.Length);
        return new RasterResult
        {
            Data = data,
            ContentType = format.ToContentType(),
            Width = 256,
            Height = 256,
            Srid = 3857
        };
    }

    private sealed record MosaicTilePlan
    {
        public required string TileFormat { get; init; }

        public required string TileCreationOptions { get; init; }

        public required string TileExpression { get; init; }

        public required IReadOnlyList<StretchBounds>? StretchBounds { get; init; }
    }

    private async Task<MosaicTilePlan> PlanMosaicTileAsync(
        SourceRangeRequest source,
        RasterFormat format,
        CancellationToken cancellationToken)
    {
        var formatName = format.ToGdalDriverName();
        if (!_allowedOutputFormats.Contains(formatName))
        {
            throw new ArgumentException($"Unsupported GDAL driver name: {formatName}");
        }

        var tileFormat = formatName;
        var tileCreationOptions = "";
        if (formatName == "COG")
        {
            (tileFormat, tileCreationOptions) = await ResolveCogOptionsAsync(
                source.Connection, blockSize: 256,
                includeOverviewResampling: false, cancellationToken).ConfigureAwait(false);
        }

        var stats = await ReadSourceRangeAsync(source, cancellationToken).ConfigureAwait(false);
        return new MosaicTilePlan
        {
            TileFormat = tileFormat,
            TileCreationOptions = tileCreationOptions,
            TileExpression = RasterCorrectedNearestSql.RestoreAfterMosaic("rast", "(SELECT rast FROM tile_metadata)"),
            StretchBounds = BuildAutoTileStretchBounds(stats),
        };
    }

    public async Task<RasterResult?> GetMosaicImageTileAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        int level,
        int row,
        int col,
        RasterFormat format = RasterFormat.PNG,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return null;
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var plan = await PlanMosaicTileAsync(
            new SourceRangeRequest { Connection = connection, LayerId = layerId, RasterIds = rasterIds },
            format,
            cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        // Same tile-envelope-aligned approach as GetImageTileAsync: build a 256Ã—256
        // reference raster in EPSG:3857 and transform each source directly onto it so the mosaic covers
        // exactly ST_TileEnvelope(z,x,y) with nodata for uncovered pixels.
        command.CommandText = $"""
            WITH requested AS (
                SELECT unnest(@rasterIds) AS raster_id
            ),
            tile_bounds AS (
                SELECT ST_TileEnvelope(@level, @col, @row) AS geom
            ),
            tile_ref AS (
                SELECT ST_MakeEmptyRaster(
                    256, 256,
                    ST_XMin(tb.geom),
                    ST_YMax(tb.geom),
                    (ST_XMax(tb.geom) - ST_XMin(tb.geom)) / 256.0,
                    -((ST_YMax(tb.geom) - ST_YMin(tb.geom)) / 256.0),
                    0.0, 0.0, 3857
                ) AS rast
                FROM tile_bounds tb
            ),
            source AS (
                {BuildMosaicTileSourceSelect(256, 256)}
            ),
            metadata_source AS (
                SELECT {RasterCorrectedNearestSql.MetadataHeader("original", "(SELECT rast FROM tile_ref)")} AS rast,
                       id, created_at, effective_acquisition
                FROM source WHERE rast IS NOT NULL
            ),
            tile_metadata_raw AS (
                SELECT {RasterMosaicSql.CreateMosaicAggregateExpression(mergeStrategy)} AS rast
                FROM metadata_source
            ),
            tile_metadata AS (
                SELECT {RasterCorrectedNearestSql.RestoreUndeclaredNoData("rast", "source")} AS rast
                FROM tile_metadata_raw
            ),
            merged AS (
                -- Every source is already sampled onto tile_ref, including its coverage mask.
                -- Repeating general mosaic alignment here only replans an identical grid.
                SELECT {RasterMosaicSql.CreateMosaicAggregateExpression(mergeStrategy)} AS rast
                FROM source
                WHERE rast IS NOT NULL
            )
            SELECT ST_AsGDALRaster({BuildTileDisplayRasterExpression(plan.TileExpression, "(SELECT rast FROM tile_ref)", format, plan.StretchBounds, RecordedAlphaSql.For(_rasterDataTable, "id = ANY(@rasterIds)"))}, '{plan.TileFormat}'{plan.TileCreationOptions}) AS data
            FROM merged
            WHERE rast IS NOT NULL
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterIds", rasterIds);
        AddParameter(command, "@level", level);
        AddParameter(command, "@col", col);
        AddParameter(command, "@row", row);

        var result = await RasterTileExecution.ExecuteScalarAsync(command, cancellationToken).ConfigureAwait(false);
        if (result is not byte[] data || data.Length == 0)
        {
            return null;
        }

        return new RasterResult
        {
            Data = data,
            ContentType = format.ToContentType(),
            Width = 256,
            Height = 256,
            Srid = 3857
        };
    }

    public async Task<RasterResult?> GetImageTileAsync(
        int layerId,
        long rasterId,
        RasterTileWindow window,
        RasterFormat format = RasterFormat.PNG,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var formatName = format.ToGdalDriverName();
        if (!_allowedOutputFormats.Contains(formatName))
        {
            throw new ArgumentException($"Unsupported GDAL driver name: {formatName}");
        }

        var effectiveTileFormat = formatName;
        var tileCreationOptions = "";
        if (formatName == "COG")
        {
            (effectiveTileFormat, tileCreationOptions) = await ResolveCogOptionsAsync(
                connection, blockSize: 256,
                includeOverviewResampling: false, cancellationToken).ConfigureAwait(false);
        }

        var tileStats = await GetStatisticsOnConnectionAsync(connection, layerId, rasterId, bands: null, cancellationToken).ConfigureAwait(false);
        var tileStretchBounds = BuildAutoTileStretchBounds(tileStats);

        // The tile reference raster is aligned to the gridset window bounds in the gridset SRID, so
        // ST_Transform uses that reference directly to reproject into the gridset CRS and register the
        // output onto the exact tile envelope (nodata for uncovered pixels).
        await using var dynCommand = connection.CreateCommand();
        dynCommand.CommandText = BuildImageTileCommandText(new ImageTileCommand($"WITH {BuildTileWindowCte(window)}", format, tileStretchBounds)
        {
            TileFormat = effectiveTileFormat,
            TileCreationOptions = tileCreationOptions,
            Columns = window.TileWidth,
            Rows = window.TileHeight
        });

        AddParameter(dynCommand, "@layerId", layerId);
        AddParameter(dynCommand, "@rasterId", rasterId);
        AddTileWindowParameters(dynCommand, window);

        var result = await RasterTileExecution.ExecuteScalarAsync(dynCommand, cancellationToken).ConfigureAwait(false);
        if (result is not byte[] data || data.Length == 0)
        {
            return null;
        }

        return new RasterResult
        {
            Data = data,
            ContentType = format.ToContentType(),
            Width = window.TileWidth,
            Height = window.TileHeight,
            Srid = window.Srid
        };
    }

    public async Task<RasterResult?> GetMosaicImageTileAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        RasterTileWindow window,
        RasterFormat format = RasterFormat.PNG,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return null;
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var plan = await PlanMosaicTileAsync(
            new SourceRangeRequest { Connection = connection, LayerId = layerId, RasterIds = rasterIds },
            format,
            cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH requested AS (
                SELECT unnest(@rasterIds) AS raster_id
            ),
            {BuildTileWindowCte(window)},
            source AS (
                {BuildMosaicTileSourceSelect(window.TileWidth, window.TileHeight)}
            ),
            metadata_source AS (
                SELECT {RasterCorrectedNearestSql.MetadataHeader("original", "(SELECT rast FROM tile_ref)")} AS rast,
                       id, created_at, effective_acquisition
                FROM source WHERE rast IS NOT NULL
            ),
            tile_metadata_raw AS (
                SELECT {RasterMosaicSql.CreateMosaicAggregateExpression(mergeStrategy)} AS rast
                FROM metadata_source
            ),
            tile_metadata AS (
                SELECT {RasterCorrectedNearestSql.RestoreUndeclaredNoData("rast", "source")} AS rast
                FROM tile_metadata_raw
            ),
            merged AS (
                -- Corrected sampling has already aligned every source to this exact tile grid.
                SELECT {RasterMosaicSql.CreateMosaicAggregateExpression(mergeStrategy)} AS rast
                FROM source
                WHERE rast IS NOT NULL
            )
            SELECT ST_AsGDALRaster({BuildTileDisplayRasterExpression(plan.TileExpression, "(SELECT rast FROM tile_ref)", format, plan.StretchBounds, RecordedAlphaSql.For(_rasterDataTable, "id = ANY(@rasterIds)"))}, '{plan.TileFormat}'{plan.TileCreationOptions}) AS data
            FROM merged
            WHERE rast IS NOT NULL
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterIds", rasterIds);
        AddTileWindowParameters(command, window);

        var result = await RasterTileExecution.ExecuteScalarAsync(command, cancellationToken).ConfigureAwait(false);
        if (result is not byte[] data || data.Length == 0)
        {
            return null;
        }

        return new RasterResult
        {
            Data = data,
            ContentType = format.ToContentType(),
            Width = window.TileWidth,
            Height = window.TileHeight,
            Srid = window.Srid
        };
    }

    // A 256x256 reference raster aligned to the WebMercatorQuad tile envelope. Sampling directly
    // onto it registers the output on ST_TileEnvelope(z,x,y) with nodata for uncovered pixels.
    internal const string WebMercatorTileCtes = """
        WITH tile_bounds AS (
            SELECT ST_TileEnvelope(@level, @col, @row) AS geom
        ),
        tile_ref AS (
            SELECT ST_MakeEmptyRaster(
                256, 256,
                ST_XMin(tb.geom),
                ST_YMax(tb.geom),
                (ST_XMax(tb.geom) - ST_XMin(tb.geom)) / 256.0,
                -((ST_YMax(tb.geom) - ST_YMin(tb.geom)) / 256.0),
                0.0, 0.0, 3857
            ) AS rast
            FROM tile_bounds tb
        )
        """;

    // Also used by the block-read integration test to inspect the executed plan.
    internal string BuildImageTileCommandText(ImageTileCommand tile)
    {
        var pixels = _blocks.RequestWindow("rd", "tb.geom", new RasterOutputSize(tile.Columns, tile.Rows));
        var sampled = RasterCorrectedNearestSql.SampleOverRaster("tile_source.pixels", "tile_ref.rast", "rd.convex_hull");
        return $"""
            {tile.TileCtes}
            SELECT ST_AsGDALRaster(
                {BuildTileDisplayRasterExpression(sampled, "tile_ref.rast", tile.Format, tile.StretchBounds, RecordedAlphaSql.For(_rasterDataTable, "id = @rasterId"))},
                '{tile.TileFormat}'{tile.TileCreationOptions}
            ) AS data
            FROM {_rasterDataTable} rd, tile_bounds tb, tile_ref,
                 LATERAL (SELECT {pixels} AS pixels) AS tile_source
            WHERE rd.layer_id = @layerId AND rd.id = @rasterId
              AND {RasterBlockSql.MeetsWindow("rd", "tb.geom")}
            """;
    }

    private string BuildMosaicTileSourceSelect(int columns, int rows)
    {
        var pixels = _blocks.RequestWindow("rd", "tb.geom", new RasterOutputSize(columns, rows));
        return $"""
            SELECT {RasterCorrectedNearestSql.SampleCoverageOverRaster("tile_source.pixels", "tile_ref.rast", "rd.convex_hull")} AS rast,
                   tile_source.pixels AS original,
                   rd.id,
                   rd.created_at,
                   COALESCE(rd.acquisition_date, rd.created_at) AS effective_acquisition
            FROM {_rasterDataTable} rd, tile_bounds tb, tile_ref,
                 LATERAL (SELECT {pixels} AS pixels) AS tile_source
            WHERE rd.layer_id = @layerId
              AND rd.id IN (SELECT raster_id FROM requested)
              AND {RasterBlockSql.MeetsWindow("rd", "tb.geom")}
            """;
    }

    // Builds the tile_bounds/tile_ref CTE for a gridset tile window: an envelope in the gridset
    // SRID and a reference raster of the requested pixel dimensions aligned to that envelope. This
    // is the gridset-parameterized form of the Web Mercator ST_TileEnvelope reference raster.
    private static string BuildTileWindowCte(RasterTileWindow window)
        => $"""
            tile_bounds AS (
                SELECT ST_MakeEnvelope(@tileMinX, @tileMinY, @tileMaxX, @tileMaxY, @tileSrid) AS geom
            ),
            tile_ref AS (
                SELECT ST_MakeEmptyRaster(
                    {window.TileWidth.ToString(CultureInfo.InvariantCulture)},
                    {window.TileHeight.ToString(CultureInfo.InvariantCulture)},
                    ST_XMin(tb.geom),
                    ST_YMax(tb.geom),
                    (ST_XMax(tb.geom) - ST_XMin(tb.geom)) / {window.TileWidth.ToString(CultureInfo.InvariantCulture)}.0,
                    -((ST_YMax(tb.geom) - ST_YMin(tb.geom)) / {window.TileHeight.ToString(CultureInfo.InvariantCulture)}.0),
                    0.0, 0.0, @tileSrid
                ) AS rast
                FROM tile_bounds tb
            )
            """;

    private static void AddTileWindowParameters(DbCommand command, RasterTileWindow window)
    {
        AddParameter(command, "@tileMinX", window.MinX);
        AddParameter(command, "@tileMinY", window.MinY);
        AddParameter(command, "@tileMaxX", window.MaxX);
        AddParameter(command, "@tileMaxY", window.MaxY);
        AddParameter(command, "@tileSrid", window.Srid);
    }

    public async Task<RasterStatistics[]> GetStatisticsAsync(int layerId, long rasterId, int[]? bands = null, RasterIdentifyRendering? rendering = null, CancellationToken cancellationToken = default)
    {
        // A renderingRule changes the pixels (clip/stretch/colormap), so the persisted raw-source
        // statistics no longer apply; compute the rendered statistics fresh from the source raster.
        if (rendering is { HasRendering: true })
        {
            return await GetRenderedStatisticsAsync(layerId, rasterId, bands, rendering.Value, cancellationToken).ConfigureAwait(false);
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await GetStatisticsOnConnectionAsync(connection, layerId, rasterId, bands, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterStatistics[]> GetStatisticsOnConnectionAsync(
        DbConnection connection,
        int layerId,
        long rasterId,
        int[]? bands,
        CancellationToken cancellationToken)
    {
        // Serve persisted statistics (written at import time, or backfilled below). Computing
        // ST_SummaryStats per request scans every raster pixel and takes tens of seconds on
        // real-world datasets, so the request path must never recompute.
        var stats = await ReadOrBackfillRasterStatisticsAsync(
            new SourceRangeRequest { Connection = connection, LayerId = layerId, RasterIds = [rasterId] },
            cancellationToken).ConfigureAwait(false);

        if (bands != null)
        {
            var ordered = OrderStatisticsByRequestedBands(stats, bands);
            PostgresRasterLog.StatisticsCalculated(_logger, layerId, rasterId, ordered.Length);
            return ordered;
        }

        PostgresRasterLog.StatisticsCalculated(_logger, layerId, rasterId, stats.Count);
        return stats.ToArray();
    }

    public async Task<RasterStatistics[]> GetMosaicStatisticsAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        int[]? bands = null,
        RasterIdentifyRendering? rendering = null,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return Array.Empty<RasterStatistics>();
        }

        // A renderingRule changes the pixels, so the persisted raw-source mosaic statistics no
        // longer apply; compute the rendered mosaic statistics fresh.
        if (rendering is { HasRendering: true })
        {
            return await GetRenderedMosaicStatisticsAsync(layerId, rasterIds, mergeStrategy, bands, rendering.Value, cancellationToken).ConfigureAwait(false);
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await GetMosaicStatisticsOnConnectionAsync(connection, layerId, rasterIds, mergeStrategy, bands, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterStatistics[]> GetMosaicStatisticsOnConnectionAsync(
        DbConnection connection,
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        int[]? bands,
        CancellationToken cancellationToken)
    {
        await _schemaGuard.VerifyRequirementAsync(
            connection,
            DatabaseSchemaRequirement.RasterLayerStatistics,
            cancellationToken).ConfigureAwait(false);

        // Mosaic statistics are keyed by (layer, merge strategy, raster-id set) so any change
        // to the layer's raster membership invalidates the persisted rows automatically.
        var signature = CreateMosaicSignature(rasterIds);
        var strategyKey = mergeStrategy.ToString();

        var stats = await ReadPersistedLayerStatisticsAsync(connection, transaction: null, layerId, strategyKey, signature, cancellationToken).ConfigureAwait(false);

        if (stats.Count == 0)
        {
            stats = await BackfillLayerStatisticsAsync(connection, layerId, rasterIds, mergeStrategy, strategyKey, signature, cancellationToken).ConfigureAwait(false);
        }

        if (bands != null)
        {
            return OrderStatisticsByRequestedBands(stats, bands);
        }

        return stats.ToArray();
    }

    internal static RasterStatistics[] OrderStatisticsByRequestedBands(
        IReadOnlyList<RasterStatistics> stats,
        int[] bands)
    {
        var byBand = new Dictionary<int, RasterStatistics>(stats.Count);
        foreach (var stat in stats)
        {
            byBand.TryAdd(stat.Band, stat);
        }

        var ordered = new List<RasterStatistics>(bands.Length);
        foreach (var band in bands)
        {
            if (byBand.TryGetValue(band, out var match))
            {
                ordered.Add(match);
            }
        }

        return ordered.ToArray();
    }

    // =============================================================================
    // Statistics persistence (compute-once-then-persist backfill)
    // =============================================================================

    private async Task<List<RasterStatistics>> BackfillRasterStatisticsAsync(
        DbConnection connection,
        int layerId,
        long rasterId,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireBackfillLockAsync(connection, transaction, RasterStatisticsLockNamespace, HashLockKey(rasterId), cancellationToken).ConfigureAwait(false);

        // Another request may have computed and committed while we waited on the lock.
        var persisted = await ReadPersistedRasterStatisticsAsync(connection, transaction, rasterId, cancellationToken).ConfigureAwait(false);
        if (persisted.Count > 0)
        {
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return persisted;
        }

        try
        {
            // Grant this single-flight transaction the dedicated compute budget so a
            // county-scale ST_SummaryStats can finish and persist instead of timing out.
            await ApplyStatisticsComputeBudgetAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

            // Compute and persist in a single statement (mirrors the import-time
            // ComputeAndStoreStatisticsAsync semantics, including nodata_pixel_count).
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandTimeout = StatisticsComputeTimeoutSeconds;
                command.CommandText = $"""
                    INSERT INTO {_rasterStatisticsTable}
                        (raster_data_id, band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count)
                    SELECT @rasterId, sub.*
                    FROM ({SingleRasterStatisticsSql()}) AS sub
                    ON CONFLICT (raster_data_id, band_number) DO NOTHING
                    """;
                AddParameter(command, "@layerId", layerId);
                AddParameter(command, "@rasterId", rasterId);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var stats = await ReadPersistedRasterStatisticsAsync(connection, transaction, rasterId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            PostgresRasterLog.RasterStatisticsBackfilled(_logger, layerId, rasterId, stats.Count);
            return stats;
        }
        catch (PostgresException ex)
        {
            // Persistence is best-effort: fall back to computing without persisting so
            // read-only deployments keep working (at the old per-request cost).
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            PostgresRasterLog.RasterStatisticsPersistFailed(_logger, ex, layerId, rasterId);
            return await ComputeRasterStatisticsAsync(connection, layerId, rasterId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<List<RasterStatistics>> BackfillLayerStatisticsAsync(
        DbConnection connection,
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        string strategyKey,
        string signature,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireBackfillLockAsync(connection, transaction, LayerStatisticsLockNamespace, layerId, cancellationToken).ConfigureAwait(false);

        // Grant this single-flight transaction the dedicated compute budget so a large-mosaic
        // ST_SummaryStats can finish and persist instead of timing out.
        await ApplyStatisticsComputeBudgetAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        List<RasterStatistics> persisted;
        try
        {
            persisted = await ReadPersistedLayerStatisticsAsync(connection, transaction, layerId, strategyKey, signature, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Table could not be provisioned (read-only deployment); compute without persisting.
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            PostgresRasterLog.LayerStatisticsPersistFailed(_logger, ex, layerId);
            return await ComputeMosaicStatisticsAsync(connection, transaction: null, layerId, rasterIds, mergeStrategy, cancellationToken).ConfigureAwait(false);
        }

        if (persisted.Count > 0)
        {
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return persisted;
        }

        var computed = await ComputeMosaicStatisticsAsync(connection, transaction, layerId, rasterIds, mergeStrategy, cancellationToken).ConfigureAwait(false);
        if (computed.Count == 0)
        {
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return computed;
        }

        try
        {
            // Prune rows computed for a previous raster-id set of this strategy, then persist.
            await using (var prune = connection.CreateCommand())
            {
                prune.Transaction = transaction;
                prune.CommandText = $"""
                    DELETE FROM {_rasterLayerStatisticsTable}
                    WHERE layer_id = @layerId AND merge_strategy = @strategy AND raster_signature <> @signature
                    """;
                AddParameter(prune, "@layerId", layerId);
                AddParameter(prune, "@strategy", strategyKey);
                AddParameter(prune, "@signature", signature);
                await prune.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var band in computed)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = $"""
                    INSERT INTO {_rasterLayerStatisticsTable}
                        (layer_id, merge_strategy, raster_signature, band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count)
                    VALUES (@layerId, @strategy, @signature, @band, @min, @max, @mean, @stddev, @validCount, @noDataCount)
                    ON CONFLICT (layer_id, merge_strategy, raster_signature, band_number) DO NOTHING
                    """;
                AddParameter(insert, "@layerId", layerId);
                AddParameter(insert, "@strategy", strategyKey);
                AddParameter(insert, "@signature", signature);
                AddParameter(insert, "@band", band.Band);
                AddParameter(insert, "@min", (object?)band.MinValue ?? DBNull.Value);
                AddParameter(insert, "@max", (object?)band.MaxValue ?? DBNull.Value);
                AddParameter(insert, "@mean", (object?)band.MeanValue ?? DBNull.Value);
                AddParameter(insert, "@stddev", (object?)band.StandardDeviation ?? DBNull.Value);
                AddParameter(insert, "@validCount", band.ValidPixelCount);
                AddParameter(insert, "@noDataCount", band.NoDataPixelCount);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            PostgresRasterLog.LayerStatisticsBackfilled(_logger, layerId, rasterIds.Length, strategyKey, computed.Count);
        }
        catch (PostgresException ex)
        {
            // Persistence is best-effort; still serve the computed values.
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            PostgresRasterLog.LayerStatisticsPersistFailed(_logger, ex, layerId);
        }

        return computed;
    }

    private async Task<List<RasterStatistics>> ReadPersistedRasterStatisticsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        long rasterId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT band_number, min_value, max_value, mean_value, std_dev,
                   valid_pixel_count, nodata_pixel_count
            FROM {_rasterStatisticsTable}
            WHERE raster_data_id = @rasterId
            ORDER BY band_number
            """;
        AddParameter(command, "@rasterId", rasterId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await ReadStatisticsRowsAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<RasterStatistics>> ReadPersistedLayerStatisticsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        int layerId,
        string strategyKey,
        string signature,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                SELECT band_number, min_value, max_value, mean_value, std_dev,
                       valid_pixel_count, nodata_pixel_count
                FROM {_rasterLayerStatisticsTable}
                WHERE layer_id = @layerId AND merge_strategy = @strategy AND raster_signature = @signature
                ORDER BY band_number
                """;
            AddParameter(command, "@layerId", layerId);
            AddParameter(command, "@strategy", strategyKey);
            AddParameter(command, "@signature", signature);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await ReadStatisticsRowsAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (transaction is null && ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Test fixtures and legacy read-only callers can deliberately bypass the production
            // schema guard. Treat their absent snapshot table as a cache miss so the backfill
            // path computes without persisting. Production reaches this code only after the
            // journal/physical-schema guard has proved the migration-owned table exists.
            return [];
        }
    }

    // Materialize the aggregate once per band before expanding its fields. Missing native
    // blocks yield no statistics, while a band made entirely of NoData has a count of zero.
    private string SingleRasterStatisticsSql() => $"""
        WITH per_band AS MATERIALIZED (
            SELECT g.band_num, {_blocks.NativeBandStatistics("rd", "g.band_num")} AS stats,
                   rd.width::bigint * rd.height::bigint AS total_pixels
            FROM {_rasterDataTable} rd
            CROSS JOIN generate_series(1, rd.band_count) AS g(band_num)
            WHERE rd.layer_id = @layerId AND rd.id = @rasterId
        )
        SELECT band_num, (stats).min, (stats).max, (stats).mean, (stats).stddev,
               (stats).count, GREATEST(total_pixels - (stats).count, 0)
        FROM per_band
        WHERE (stats).count IS NOT NULL
        """;

    private async Task<List<RasterStatistics>> ComputeRasterStatisticsAsync(
        DbConnection connection,
        int layerId,
        long rasterId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = StatisticsComputeTimeoutSeconds;
        command.CommandText = $"{SingleRasterStatisticsSql()} ORDER BY band_num";
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterId", rasterId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await ReadStatisticsRowsAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<RasterStatistics>> ComputeMosaicStatisticsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = StatisticsComputeTimeoutSeconds;
        command.CommandText = CreateMosaicStatisticsCommandText(mergeStrategy);
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterIds", rasterIds);
        AddParameter(command, "@maximumStatisticsSampleSlots", _maximumStatisticsSampleSlots);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var statistics = new List<RasterStatistics>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reader.GetBoolean(0))
            {
                throw new RasterStatisticsBudgetExceededException(_maximumStatisticsSampleSlots);
            }

            // The left join retains allocation status for an empty or rejected mosaic.
            if (reader.IsDBNull(1))
            {
                continue;
            }

            statistics.Add(new RasterStatistics
            {
                Band = reader.GetInt32(1),
                MinValue = reader.IsDBNull(2) ? null : reader.GetDouble(2),
                MaxValue = reader.IsDBNull(3) ? null : reader.GetDouble(3),
                MeanValue = reader.IsDBNull(4) ? null : reader.GetDouble(4),
                StandardDeviation = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                ValidPixelCount = reader.IsDBNull(6) ? 0 : reader.GetInt64(6),
                NoDataPixelCount = 0
            });
        }

        return statistics;
    }

    private string CreateMosaicStatisticsSourceCte()
        => $"""
            source AS MATERIALIZED (
                SELECT CASE
                           WHEN width IS NULL OR height IS NULL
                             OR upper_left_x IS NULL OR upper_left_y IS NULL
                             OR scale_x IS NULL OR scale_y IS NULL
                           THEN NULL::raster
                           ELSE ST_MakeEmptyRaster(
                               width, height,
                               upper_left_x, upper_left_y,
                               scale_x, scale_y,
                               skew_x, skew_y,
                               COALESCE(srid, 0))
                       END AS rast,
                       COALESCE(band_count, 0) AS band_count,
                       id,
                       created_at,
                       COALESCE(acquisition_date, created_at) AS effective_acquisition
                FROM {_rasterDataTable}
                WHERE layer_id = @layerId
                  AND id IN (SELECT raster_id FROM requested)
            )
            """;

    // Also used by the provider integration test to inspect the actual rejected execution plan.
    internal string CreateMosaicStatisticsCommandText(RasterMergeStrategy mergeStrategy)
        => $"""
            WITH requested AS (
                SELECT unnest(@rasterIds) AS raster_id
            ),
            {CreateMosaicStatisticsSourceCte()},
            {RasterStatisticsAllocationSql.CreateHeaderCtes()},
            admitted_pixels AS MATERIALIZED (
                SELECT {_blocks.All("s")} AS rast, s.id, s.created_at, s.effective_acquisition
                FROM admitted_source s
            ),
            merged AS (
                SELECT {RasterMosaicSql.CreateMosaicAggregateExpression(
                    mergeStrategy,
                    new RasterMosaicExpressionOptions { AlignToSourceCte = "admitted_pixels" })} AS rast
                FROM admitted_pixels
                WHERE rast IS NOT NULL
            )
            SELECT allocation.admitted, summary.band,
                   (summary.stats).min AS min_value,
                   (summary.stats).max AS max_value,
                   (summary.stats).mean AS mean_value,
                   (summary.stats).stddev AS std_dev,
                   (summary.stats).count AS valid_count
            FROM allocation
            LEFT JOIN LATERAL (
                SELECT generate_series(1, ST_NumBands(rast)) AS band,
                       ST_SummaryStats(rast, generate_series(1, ST_NumBands(rast))) AS stats
                FROM merged
                WHERE rast IS NOT NULL
            ) summary ON TRUE
            ORDER BY summary.band
            """;

    private static async Task<List<RasterStatistics>> ReadStatisticsRowsAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        var stats = new List<RasterStatistics>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            stats.Add(new RasterStatistics
            {
                Band = reader.GetInt32(0),
                MinValue = reader.IsDBNull(1) ? null : reader.GetDouble(1),
                MaxValue = reader.IsDBNull(2) ? null : reader.GetDouble(2),
                MeanValue = reader.IsDBNull(3) ? null : reader.GetDouble(3),
                StandardDeviation = reader.IsDBNull(4) ? null : reader.GetDouble(4),
                ValidPixelCount = reader.IsDBNull(5) ? 0 : reader.GetInt64(5),
                NoDataPixelCount = !reader.IsDBNull(6) ? reader.GetInt64(6) : 0
            });
        }

        return stats;
    }

    private static async Task AcquireBackfillLockAsync(
        DbConnection connection,
        DbTransaction transaction,
        int lockNamespace,
        int lockKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_advisory_xact_lock(@namespace, @lockKey);";
        AddParameter(command, "@namespace", lockNamespace);
        AddParameter(command, "@lockKey", lockKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyStatisticsComputeBudgetAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = FormattableString.Invariant(
            $"SET LOCAL statement_timeout = {StatisticsComputeTimeoutSeconds * 1000}");
        command.CommandTimeout = StatisticsComputeTimeoutSeconds;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int HashLockKey(long value) => unchecked((int)value ^ (int)(value >>> 32));

    private static string CreateMosaicSignature(long[] rasterIds)
    {
        var ordered = rasterIds.Distinct().Order().ToArray();
        var joined = string.Join(",", ordered);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return string.Create(CultureInfo.InvariantCulture, $"{ordered.Length}:{Convert.ToHexStringLower(hash)}");
    }

    public async Task<RasterExtent?> GetExtentAsync(int layerId, long rasterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ST_XMin(envelope) AS xmin,
                   ST_YMin(envelope) AS ymin,
                   ST_XMax(envelope) AS xmax,
                   ST_YMax(envelope) AS ymax,
                   srid
            FROM {_rasterDataTable}
            WHERE layer_id = @layerId AND id = @rasterId
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterId", rasterId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new RasterExtent
        {
            XMin = reader.GetDouble(0),
            YMin = reader.GetDouble(1),
            XMax = reader.GetDouble(2),
            YMax = reader.GetDouble(3),
            Srid = reader.GetInt32(4)
        };
    }

    public Task<RasterInfo?> GetPrimaryRasterInfoAsync(int layerId, CancellationToken cancellationToken = default)
        => ReadPrimaryRasterAsync(layerId, BandNoDataProjection, cancellationToken);

    public Task<RasterInfo?> GetPrimaryRasterGridAsync(int layerId, CancellationToken cancellationToken = default)
        => ReadPrimaryRasterAsync(layerId, UnavailableBandNoDataProjection, cancellationToken);

    private async Task<RasterInfo?> ReadPrimaryRasterAsync(int layerId, string noDataProjection, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {RasterHeaderSelectColumns(noDataProjection)}
            FROM {_rasterDataTable}
            WHERE layer_id = @layerId
            ORDER BY COALESCE(acquisition_date, created_at) DESC, created_at DESC, id DESC
            LIMIT 1
            """;
        AddParameter(command, "@layerId", layerId);

        var rasters = await ReadUnlessRasterStorageMissingAsync(
            connection, () => ReadRasterInfosAsync(command, cancellationToken), cancellationToken).ConfigureAwait(false) ?? [];
        if (rasters is not [var info, ..])
        {
            PostgresRasterLog.RasterListRetrieved(_logger, layerId, 0);
            return null;
        }

        PostgresRasterLog.RasterInfoRetrieved(_logger, layerId, info.Id, info.Width, info.Height);
        return info;
    }

    // Raster storage is optional (see PostgresRasterStorageProbe): on a feature-only install
    // a lookup returns default, read as "no rasters", and callers answer their existing
    // not-found. A missing table while postgis_raster IS installed still fails.
    private static async Task<T?> ReadUnlessRasterStorageMissingAsync<T>(
        DbConnection connection,
        Func<Task<T>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            if (await PostgresRasterStorageProbe.IsInstalledAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }

            return default;
        }
    }

    public async Task<RasterHistogram[]> GetHistogramsAsync(
        int layerId,
        long rasterId,
        int[]? bands = null,
        int binCount = 256,
        RasterIdentifyRendering? rendering = null,
        CancellationToken cancellationToken = default)
    {
        // A renderingRule changes the pixel values, so the histogram must be computed over the
        // rendered raster (clip/stretch/colormap) rather than the raw source.
        if (rendering is { HasRendering: true })
        {
            return await GetRenderedHistogramsAsync(layerId, rasterId, bands, binCount, rendering.Value, cancellationToken).ConfigureAwait(false);
        }

        // Clamp the bin count to a sensible range so abusive callers can't
        // request 100 000-bucket histograms. 256 matches desktop GSR client defaults.
        if (binCount <= 0)
        {
            binCount = 256;
        }
        else if (binCount > 1024)
        {
            binCount = 1024;
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await GetHistogramsOnConnectionAsync(connection, layerId, rasterId, bands, binCount, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterHistogram[]> GetHistogramsOnConnectionAsync(
        DbConnection connection,
        int layerId,
        long rasterId,
        int[]? bands,
        int binCount,
        CancellationToken cancellationToken)
    {
        // Resolve band list (defer to ST_NumBands when caller supplied none).
        int[] effectiveBands;
        if (bands is { Length: > 0 })
        {
            effectiveBands = bands;
        }
        else
        {
            await using var bandsCommand = connection.CreateCommand();
            bandsCommand.CommandText = $"""
                SELECT band_count
                FROM {_rasterDataTable}
                WHERE layer_id = @layerId AND id = @rasterId
                """;
            AddParameter(bandsCommand, "@layerId", layerId);
            AddParameter(bandsCommand, "@rasterId", rasterId);
            var bandCountResult = await bandsCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (bandCountResult is null or DBNull)
            {
                return Array.Empty<RasterHistogram>();
            }

            var totalBands = bandCountResult switch
            {
                int intValue => intValue,
                long longValue => checked((int)longValue),
                _ => Convert.ToInt32(bandCountResult, System.Globalization.CultureInfo.InvariantCulture)
            };
            effectiveBands = new int[totalBands];
            for (var i = 0; i < totalBands; i++)
            {
                effectiveBands[i] = i + 1;
            }
        }

        // Fast path: compute every band's histogram in a single SQL round-trip via
        // a LATERAL join over unnest(@bands). For an N-band raster this collapses N
        // network round-trips into 1. PostGIS ST_Histogram can fail on uniform-value
        // rasters, so on any error we fall back to the per-band loop below which
        // preserves the original partial-failure behaviour.
        var batched = await TryGetHistogramsBatchedAsync(
            connection, layerId, rasterId, effectiveBands, binCount, cancellationToken).ConfigureAwait(false);
        if (batched is not null)
        {
            return batched;
        }

        var results = new List<RasterHistogram>(effectiveBands.Length);
        foreach (var band in effectiveBands)
        {
            await using var histogramCommand = connection.CreateCommand();
            histogramCommand.CommandText = $"""
                SELECT (h).min AS bin_min,
                       (h).max AS bin_max,
                       (h).count AS bin_count
                FROM (
                    SELECT ST_Histogram({_blocks.All("rd")}, @band, @binCount, false) AS h
                    FROM {_rasterDataTable} rd
                    WHERE rd.layer_id = @layerId AND rd.id = @rasterId
                ) sub
                """;
            AddParameter(histogramCommand, "@layerId", layerId);
            AddParameter(histogramCommand, "@rasterId", rasterId);
            AddParameter(histogramCommand, "@band", band);
            AddParameter(histogramCommand, "@binCount", binCount);

            var counts = new long[binCount];
            double overallMin = double.NaN;
            double overallMax = double.NaN;
            var index = 0;

            try
            {
                await using var histogramReader = await histogramCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await histogramReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var binMin = histogramReader.IsDBNull(0) ? double.NaN : histogramReader.GetDouble(0);
                    var binMax = histogramReader.IsDBNull(1) ? double.NaN : histogramReader.GetDouble(1);
                    var count = histogramReader.IsDBNull(2) ? 0L :
                        histogramReader.GetValue(2) switch
                        {
                            long longValue => longValue,
                            int intValue => (long)intValue,
                            _ => Convert.ToInt64(histogramReader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture)
                        };

                    if (index < counts.Length)
                    {
                        counts[index] = count;
                    }

                    if (index == 0)
                    {
                        overallMin = binMin;
                    }

                    if (!double.IsNaN(binMax))
                    {
                        overallMax = binMax;
                    }

                    index++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // PostGIS ST_Histogram fails on uniform-value rasters; surface an empty
                // histogram so the endpoint stays well-shaped instead of 500ing.
                PostgresRasterLog.HistogramFailed(_logger, ex, layerId, rasterId, band);
                results.Add(new RasterHistogram
                {
                    Band = band,
                    BinCount = 0,
                    Min = 0,
                    Max = 0,
                    Counts = Array.Empty<long>()
                });
                continue;
            }

            // Trim trailing slots if PostGIS produced fewer bins than requested.
            if (index < binCount)
            {
                Array.Resize(ref counts, index);
            }

            results.Add(new RasterHistogram
            {
                Band = band,
                BinCount = counts.Length,
                Min = double.IsNaN(overallMin) ? 0 : overallMin,
                Max = double.IsNaN(overallMax) ? 0 : overallMax,
                Counts = counts
            });
        }

        return results.ToArray();
    }

    private string AllPixelsMosaicSource => $"""
        SELECT {_blocks.All("rd")} AS rast,
               rd.id,
               rd.created_at,
               COALESCE(rd.acquisition_date, rd.created_at) AS effective_acquisition
        FROM {_rasterDataTable} rd
        WHERE rd.layer_id = @layerId
          AND rd.id IN (SELECT raster_id FROM requested)
        """;

    public async Task<RasterHistogram[]> GetMosaicHistogramsAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        int[]? bands = null,
        int binCount = 256,
        RasterIdentifyRendering? rendering = null,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return Array.Empty<RasterHistogram>();
        }

        // A renderingRule changes the pixel values, so the histogram must be computed over the
        // rendered mosaic (clip/stretch/colormap) rather than the raw merged source.
        if (rendering is { HasRendering: true })
        {
            return await GetRenderedMosaicHistogramsAsync(layerId, rasterIds, mergeStrategy, bands, binCount, rendering.Value, cancellationToken).ConfigureAwait(false);
        }

        if (binCount <= 0)
        {
            binCount = 256;
        }
        else if (binCount > 1024)
        {
            binCount = 1024;
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await GetMosaicHistogramsOnConnectionAsync(connection, layerId, rasterIds, mergeStrategy, bands, binCount, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterHistogram[]> GetMosaicHistogramsOnConnectionAsync(
        DbConnection connection,
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        int[]? bands,
        int binCount,
        CancellationToken cancellationToken)
    {
        int[] effectiveBands;
        if (bands is { Length: > 0 })
        {
            effectiveBands = bands;
        }
        else
        {
            await using var bandsCommand = connection.CreateCommand();
            bandsCommand.CommandText = $"""
                WITH requested AS (
                    SELECT unnest(@rasterIds) AS raster_id
                ),
                source AS (
                    {AllPixelsMosaicSource}
                ),
                merged AS (
                    SELECT {CreateMosaicAggregateExpression(mergeStrategy)} AS rast
                    FROM source
                    WHERE rast IS NOT NULL
                )
                SELECT ST_NumBands(rast)
                FROM merged
                WHERE rast IS NOT NULL
                """;
            AddParameter(bandsCommand, "@layerId", layerId);
            AddParameter(bandsCommand, "@rasterIds", rasterIds);
            var bandCountResult = await bandsCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (bandCountResult is null or DBNull)
            {
                return Array.Empty<RasterHistogram>();
            }

            var totalBands = Convert.ToInt32(bandCountResult, System.Globalization.CultureInfo.InvariantCulture);
            effectiveBands = new int[totalBands];
            for (var i = 0; i < totalBands; i++)
            {
                effectiveBands[i] = i + 1;
            }
        }

        var results = new List<RasterHistogram>(effectiveBands.Length);
        foreach (var band in effectiveBands)
        {
            await using var histogramCommand = connection.CreateCommand();
            histogramCommand.CommandText = $"""
                WITH requested AS (
                    SELECT unnest(@rasterIds) AS raster_id
                ),
                source AS (
                    {AllPixelsMosaicSource}
                ),
                merged AS (
                    SELECT {CreateMosaicAggregateExpression(mergeStrategy)} AS rast
                    FROM source
                    WHERE rast IS NOT NULL
                )
                SELECT (h).min AS bin_min,
                       (h).max AS bin_max,
                       (h).count AS bin_count
                FROM (
                    SELECT ST_Histogram(rast, @band, @binCount, false) AS h
                    FROM merged
                    WHERE rast IS NOT NULL
                ) sub
                """;
            AddParameter(histogramCommand, "@layerId", layerId);
            AddParameter(histogramCommand, "@rasterIds", rasterIds);
            AddParameter(histogramCommand, "@band", band);
            AddParameter(histogramCommand, "@binCount", binCount);

            var counts = new long[binCount];
            double overallMin = double.NaN;
            double overallMax = double.NaN;
            var index = 0;

            try
            {
                await using var histogramReader = await histogramCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await histogramReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var binMin = histogramReader.IsDBNull(0) ? double.NaN : histogramReader.GetDouble(0);
                    var binMax = histogramReader.IsDBNull(1) ? double.NaN : histogramReader.GetDouble(1);
                    var count = histogramReader.IsDBNull(2) ? 0L : Convert.ToInt64(histogramReader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture);

                    if (index < counts.Length)
                    {
                        counts[index] = count;
                    }

                    if (index == 0)
                    {
                        overallMin = binMin;
                    }

                    if (!double.IsNaN(binMax))
                    {
                        overallMax = binMax;
                    }

                    index++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                PostgresRasterLog.HistogramFailed(_logger, ex, layerId, rasterIds[0], band);
                results.Add(new RasterHistogram
                {
                    Band = band,
                    BinCount = 0,
                    Min = 0,
                    Max = 0,
                    Counts = Array.Empty<long>()
                });
                continue;
            }

            if (index < binCount)
            {
                Array.Resize(ref counts, index);
            }

            results.Add(new RasterHistogram
            {
                Band = band,
                BinCount = counts.Length,
                Min = double.IsNaN(overallMin) ? 0 : overallMin,
                Max = double.IsNaN(overallMax) ? 0 : overallMax,
                Counts = counts
            });
        }

        return results.ToArray();
    }

    // ----- AOI-clipped statistics / histograms --------------------------------
    // ImageServer computeStatisticsHistograms with a geometry parameter analyses
    // only the pixels inside the AOI. These always compute fresh (the cached
    // whole-raster statistics never apply to a clip) and reuse the same ST_Clip
    // primitive proven by ComputeZonalStatisticsAsync.

    public async Task<RasterStatistics[]> GetClippedStatisticsAsync(
        int layerId,
        long rasterId,
        byte[] clipGeometry,
        int? clipSrid,
        int[]? bands = null,
        RasterIdentifyRendering? rendering = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (rastCte, renderExtraParams) = await BuildSingleRasterAoiCteAsync(
            connection,
            new SingleRasterAoiCteRequest { LayerId = layerId, RasterId = rasterId, ClipSrid = clipSrid, Rendering = rendering },
            cancellationToken).ConfigureAwait(false);
        return await ComputeClippedStatisticsAsync(
            connection,
            rastCte,
            bands,
            command =>
            {
                AddParameter(command, "@layerId", layerId);
                AddParameter(command, "@rasterId", rasterId);
                AddClipParameters(command, clipGeometry, clipSrid, bands);
                AddRenderingParameters(command, renderExtraParams);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private sealed class SingleRasterAoiCteRequest
    {
        public required int LayerId { get; init; }

        public required long RasterId { get; init; }

        public required int? ClipSrid { get; init; }

        public required RasterIdentifyRendering? Rendering { get; init; }
    }

    // The source raster clipped to the AOI, with any renderingRule (stretch/colormap) layered on top
    // so statistics describe the rendered pixels inside the AOI.
    private async Task<(string RastCte, List<(string Name, object Value)> RenderExtraParams)> BuildSingleRasterAoiCteAsync(
        DbConnection connection,
        SingleRasterAoiCteRequest request,
        CancellationToken cancellationToken)
    {
        var renderExtraParams = new List<(string Name, object Value)>();
        var baseExpr = BuildAoiClipExpression(AoiSourcePixels, request.ClipSrid);
        var rasterExpr = request.Rendering is { HasRendering: true } rule
            ? await BuildRenderedStatsExpressionAsync(
                rule, baseExpr, AoiSourcePixels,
                stretch => ResolveStretchBoundsAsync(connection, stretch, request.LayerId, request.RasterId, null, cancellationToken),
                renderExtraParams, cancellationToken).ConfigureAwait(false)
            : baseExpr;

        var rastCte = $"""
            SELECT {rasterExpr} AS rast
            FROM {_rasterDataTable} rd,
                 LATERAL (SELECT {AoiPixels(request.ClipSrid)} AS pixels) AS aoi_source
            WHERE rd.layer_id = @layerId AND rd.id = @rasterId
            """;
        return (rastCte, renderExtraParams);
    }

    public async Task<RasterStatistics[]> GetClippedMosaicStatisticsAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        byte[] clipGeometry,
        int? clipSrid,
        int[]? bands = null,
        RasterIdentifyRendering? rendering = null,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return Array.Empty<RasterStatistics>();
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // The AOI clip is applied per-source raster before the merge (matching the export
        // pipeline); the renderingRule (stretch/colormap) is layered over the merged mosaic.
        var (rastCte, renderExtraParams) = await BuildRenderedMosaicCteAsync(
            connection,
            new RenderedMosaicCteRequest
            {
                LayerId = layerId,
                RasterIds = rasterIds,
                MergeStrategy = mergeStrategy,
                Rendering = rendering,
                SourceRasterExpression = BuildAoiClipExpression(MosaicSourcePixels, clipSrid),
                SourcePixels = AoiPixels(clipSrid)
            },
            cancellationToken).ConfigureAwait(false);
        return await ComputeClippedStatisticsAsync(
            connection,
            rastCte,
            bands,
            command =>
            {
                AddParameter(command, "@layerId", layerId);
                AddParameter(command, "@rasterIds", rasterIds);
                AddClipParameters(command, clipGeometry, clipSrid, bands);
                AddRenderingParameters(command, renderExtraParams);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<RasterHistogram[]> GetClippedHistogramsAsync(
        int layerId,
        long rasterId,
        byte[] clipGeometry,
        int? clipSrid,
        int[]? bands = null,
        int binCount = 256,
        RasterIdentifyRendering? rendering = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (rastCte, renderExtraParams) = await BuildSingleRasterAoiCteAsync(
            connection,
            new SingleRasterAoiCteRequest { LayerId = layerId, RasterId = rasterId, ClipSrid = clipSrid, Rendering = rendering },
            cancellationToken).ConfigureAwait(false);
        return await ComputeClippedHistogramsAsync(
            connection,
            rastCte,
            bands,
            binCount,
            command =>
            {
                AddParameter(command, "@layerId", layerId);
                AddParameter(command, "@rasterId", rasterId);
                AddClipParameters(command, clipGeometry, clipSrid, bands: null);
                AddRenderingParameters(command, renderExtraParams);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<RasterHistogram[]> GetClippedMosaicHistogramsAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        byte[] clipGeometry,
        int? clipSrid,
        int[]? bands = null,
        int binCount = 256,
        RasterIdentifyRendering? rendering = null,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return Array.Empty<RasterHistogram>();
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var (rastCte, renderExtraParams) = await BuildRenderedMosaicCteAsync(
            connection,
            new RenderedMosaicCteRequest
            {
                LayerId = layerId,
                RasterIds = rasterIds,
                MergeStrategy = mergeStrategy,
                Rendering = rendering,
                SourceRasterExpression = BuildAoiClipExpression(MosaicSourcePixels, clipSrid),
                SourcePixels = AoiPixels(clipSrid)
            },
            cancellationToken).ConfigureAwait(false);
        return await ComputeClippedHistogramsAsync(
            connection,
            rastCte,
            bands,
            binCount,
            command =>
            {
                AddParameter(command, "@layerId", layerId);
                AddParameter(command, "@rasterIds", rasterIds);
                AddClipParameters(command, clipGeometry, clipSrid, bands: null);
                AddRenderingParameters(command, renderExtraParams);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<RasterBandVectorSet> ReadClippedBandVectorsAsync(
        int layerId,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        byte[] clipGeometry,
        int? clipSrid,
        int[]? bands,
        int maxPixels,
        CancellationToken cancellationToken = default)
    {
        if (rasterIds.Length == 0)
        {
            return RasterBandVectorSet.Empty(bands ?? Array.Empty<int>());
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Clip each source raster to the training AOI, then union into a single mosaic raster —
        // the same clip+merge primitive computeStatisticsHistograms uses, so class statistics read
        // pixels through the shared analytics path rather than a parallel raster reader. A single
        // raster is simply a mosaic of one.
        var mergedExpr = CreateMosaicAggregateExpression(mergeStrategy);
        var rastCte = $"""
            WITH requested AS (
                SELECT unnest(@rasterIds) AS raster_id
            ),
            source AS (
                SELECT {BuildAoiClipExpression(AoiSourcePixels, clipSrid)} AS rast,
                       rd.id,
                       rd.created_at,
                       COALESCE(rd.acquisition_date, rd.created_at) AS effective_acquisition
                FROM {_rasterDataTable} rd,
                     LATERAL (SELECT {AoiPixels(clipSrid)} AS pixels) AS aoi_source
                WHERE rd.layer_id = @layerId AND rd.id IN (SELECT raster_id FROM requested)
            ),
            merged AS (
                SELECT {mergedExpr} AS rast
                FROM source
                WHERE rast IS NOT NULL
            )
            SELECT rast FROM merged WHERE merged.rast IS NOT NULL
            """;

        // Evaluate the clipped mosaic once via a MATERIALIZED CTE and compute the pixel-budget
        // guard alongside the pixel read. ST_PixelAsPoints runs inside a LEFT JOIN LATERAL gated
        // by m.px <= @maxPixels so oversized AOIs return the exact bounding pixel count without
        // materializing pixel rows, and admitted AOIs execute ST_Clip/ST_Union only once.
        var hasExplicitBands = bands is { Length: > 0 };
        var requestedBands = hasExplicitBands ? bands! : Array.Empty<int>();
        var bandColumn = new Dictionary<int, int>(requestedBands.Length);
        for (var i = 0; i < requestedBands.Length; i++)
        {
            bandColumn[requestedBands[i]] = i;
        }

        long boundingPixelCount = 0;
        int[]? effectiveBands = hasExplicitBands ? requestedBands : null;
        var hasTarget = false;
        var pixelByCell = new Dictionary<(int X, int Y), CellAccumulator>();

        await using (var read = connection.CreateCommand())
        {
            read.CommandText = $"""
                WITH target AS MATERIALIZED (
                    {rastCte}
                ),
                meta AS (
                    SELECT COALESCE(ST_Width(t.rast), 0)::bigint * COALESCE(ST_Height(t.rast), 0)::bigint AS pixel_count,
                           ST_NumBands(t.rast) AS num_bands
                    FROM target t
                    WHERE t.rast IS NOT NULL
                ),
                band_list AS (
                    SELECT b AS band
                    FROM meta m,
                         LATERAL unnest(
                             CASE
                                 WHEN @hasBands THEN @bands::int[]
                                 ELSE ARRAY(SELECT generate_series(1, GREATEST(m.num_bands, 0)))
                             END
                         ) AS b
                )
                SELECT m.pixel_count, m.num_bands, p.band, p.cell_x, p.cell_y, p.val
                FROM meta m
                CROSS JOIN target t
                LEFT JOIN LATERAL (
                    SELECT bl.band AS band, (pt).x AS cell_x, (pt).y AS cell_y, (pt).val AS val
                    FROM band_list bl,
                         LATERAL ST_PixelAsPoints(t.rast, bl.band) AS pt
                    WHERE m.pixel_count <= @maxPixels AND (pt).val IS NOT NULL
                ) AS p ON TRUE
                WHERE t.rast IS NOT NULL
                """;
            AddParameter(read, "@layerId", layerId);
            AddParameter(read, "@rasterIds", rasterIds);
            AddParameter(read, "@clipGeom", clipGeometry);
            if (clipSrid is > 0)
            {
                AddParameter(read, "@clipSrid", clipSrid.Value);
            }

            AddParameter(read, "@hasBands", hasExplicitBands);
            AddParameter(read, "@bands", requestedBands);
            AddParameter(read, "@maxPixels", maxPixels);

            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!hasTarget)
                {
                    hasTarget = true;
                    boundingPixelCount = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
                    var bandCount = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                    if (effectiveBands is null)
                    {
                        effectiveBands = Enumerable.Range(1, bandCount).ToArray();
                        for (var i = 0; i < effectiveBands.Length; i++)
                        {
                            bandColumn[effectiveBands[i]] = i;
                        }
                    }

                    if (boundingPixelCount > maxPixels)
                    {
                        return new RasterBandVectorSet
                        {
                            Bands = effectiveBands,
                            Pixels = Array.Empty<double[]>(),
                            ExceededPixelBudget = true,
                            BoundingPixelCount = boundingPixelCount,
                        };
                    }

                    if (effectiveBands.Length == 0)
                    {
                        return RasterBandVectorSet.Empty(effectiveBands);
                    }
                }

                if (reader.IsDBNull(2) || reader.IsDBNull(5))
                {
                    continue;
                }

                var band = reader.GetInt32(2);
                if (!bandColumn.TryGetValue(band, out var column))
                {
                    continue;
                }

                var key = (reader.GetInt32(3), reader.GetInt32(4));
                if (!pixelByCell.TryGetValue(key, out var accumulator))
                {
                    accumulator = new CellAccumulator(new double[effectiveBands!.Length]);
                    pixelByCell[key] = accumulator;
                }

                accumulator.Values[column] = reader.GetDouble(5);
                accumulator.Filled++;
            }
        }

        if (!hasTarget)
        {
            // No raster intersected the AOI; an honest empty signature (count 0).
            return RasterBandVectorSet.Empty(hasExplicitBands ? requestedBands : Array.Empty<int>());
        }

        // Keep only cells valid in every requested band so the covariance sample is complete.
        var pixels = new List<double[]>(pixelByCell.Count);
        pixels.AddRange(pixelByCell.Values
            .Where(accumulator => accumulator.Filled == effectiveBands!.Length)
            .Select(accumulator => accumulator.Values));

        return new RasterBandVectorSet
        {
            Bands = effectiveBands!,
            Pixels = pixels,
            ExceededPixelBudget = false,
            BoundingPixelCount = boundingPixelCount,
        };
    }

    // Mutable per-grid-cell accumulator zipping each band's pixel value into one aligned vector.
    private sealed class CellAccumulator
    {
        public CellAccumulator(double[] values) => Values = values;

        public double[] Values { get; }

        public int Filled { get; set; }
    }

    private const string AoiSourcePixels = "aoi_source.pixels";

    // The AOI in the CRS of the rd row's raster.
    private static string AoiGeometry(int? clipSrid)
        => clipSrid is > 0
            ? "ST_Transform(ST_GeomFromWKB(@clipGeom, @clipSrid), rd.srid)"
            : "ST_GeomFromWKB(@clipGeom, rd.srid)";

    // The native blocks of the rd row that meet the AOI.
    private string AoiPixels(int? clipSrid)
        => _blocks.NativeWindow("rd", AoiGeometry(clipSrid));

    private static string BuildAoiClipExpression(string pixels, int? clipSrid)
        => $"ST_Clip({pixels}, {AoiGeometry(clipSrid)}, TRUE)";

    private static void AddClipParameters(DbCommand command, byte[] clipGeometry, int? clipSrid, int[]? bands)
    {
        AddParameter(command, "@clipGeom", clipGeometry);
        if (clipSrid is > 0)
        {
            AddParameter(command, "@clipSrid", clipSrid.Value);
        }

        if (bands is { Length: > 0 })
        {
            AddParameter(command, "@bands", bands);
        }
    }

    private static async Task<RasterStatistics[]> ComputeClippedStatisticsAsync(
        DbConnection connection,
        string rastCteSql,
        int[]? bands,
        Action<DbCommand> bindParameters,
        CancellationToken cancellationToken)
    {
        var bandListSql = bands is { Length: > 0 }
            ? "SELECT b AS band FROM unnest(@bands::int[]) AS b"
            : "SELECT generate_series(1, ST_NumBands(t.rast)) AS band FROM target t";

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH target AS (
                {rastCteSql}
            ),
            band_list AS (
                {bandListSql}
            )
            SELECT bl.band,
                   (s).min AS min_value,
                   (s).max AS max_value,
                   (s).mean AS mean_value,
                   (s).stddev AS std_dev,
                   (s).count AS valid_count
            FROM target t, band_list bl,
                 LATERAL ST_SummaryStats(t.rast, bl.band) AS s
            WHERE t.rast IS NOT NULL
            ORDER BY bl.band
            """;
        bindParameters(command);

        var results = new List<RasterStatistics>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new RasterStatistics
            {
                Band = reader.GetInt32(0),
                MinValue = reader.IsDBNull(1) ? null : reader.GetDouble(1),
                MaxValue = reader.IsDBNull(2) ? null : reader.GetDouble(2),
                MeanValue = reader.IsDBNull(3) ? null : reader.GetDouble(3),
                StandardDeviation = reader.IsDBNull(4) ? null : reader.GetDouble(4),
                ValidPixelCount = reader.IsDBNull(5) ? 0 : reader.GetInt64(5),
                NoDataPixelCount = 0
            });
        }

        return results.ToArray();
    }

    private static async Task<RasterHistogram[]> ComputeClippedHistogramsAsync(
        DbConnection connection,
        string rastCteSql,
        int[]? bands,
        int binCount,
        Action<DbCommand> bindParameters,
        CancellationToken cancellationToken)
    {
        binCount = binCount switch
        {
            <= 0 => 256,
            > 1024 => 1024,
            _ => binCount
        };

        // Resolve the band list up front so each band can run in its own statement;
        // ST_Histogram aborts on a uniform-value (single-value) clip, so per-band
        // isolation lets one flat band degrade to an empty histogram without failing
        // the others.
        var effectiveBands = bands is { Length: > 0 }
            ? bands
            : await ResolveClippedBandCountAsync(connection, rastCteSql, bindParameters, cancellationToken).ConfigureAwait(false);

        var results = new List<RasterHistogram>(effectiveBands.Length);
        foreach (var band in effectiveBands)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                WITH target AS (
                    {rastCteSql}
                )
                SELECT (h).min AS bin_min, (h).max AS bin_max, (h).count AS bin_count
                FROM target t, LATERAL ST_Histogram(t.rast, @band, @binCount, false) AS h
                WHERE t.rast IS NOT NULL
                """;
            bindParameters(command);
            AddParameter(command, "@band", band);
            AddParameter(command, "@binCount", binCount);

            var counts = new List<long>(binCount);
            double min = double.NaN;
            double max = double.NaN;
            try
            {
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (counts.Count == 0 && !reader.IsDBNull(0))
                    {
                        min = reader.GetDouble(0);
                    }

                    if (!reader.IsDBNull(1))
                    {
                        max = reader.GetDouble(1);
                    }

                    counts.Add(reader.IsDBNull(2) ? 0L : Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture));
                }
            }
            catch (DbException)
            {
                // Uniform-value clip or empty intersection: emit an empty histogram for the band.
                counts.Clear();
            }

            results.Add(new RasterHistogram
            {
                Band = band,
                BinCount = counts.Count,
                Min = double.IsNaN(min) ? 0 : min,
                Max = double.IsNaN(max) ? 0 : max,
                Counts = counts.ToArray()
            });
        }

        return results.ToArray();
    }

    private static async Task<int[]> ResolveClippedBandCountAsync(
        DbConnection connection,
        string rastCteSql,
        Action<DbCommand> bindParameters,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH target AS (
                {rastCteSql}
            )
            SELECT ST_NumBands(t.rast) AS band_count
            FROM target t
            WHERE t.rast IS NOT NULL
            """;
        bindParameters(command);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result is null or DBNull)
        {
            return Array.Empty<int>();
        }

        var total = Convert.ToInt32(result, CultureInfo.InvariantCulture);
        var bands = new int[total];
        for (var i = 0; i < total; i++)
        {
            bands[i] = i + 1;
        }

        return bands;
    }

    private async Task<RasterHistogram[]?> TryGetHistogramsBatchedAsync(
        DbConnection connection,
        int layerId,
        long rasterId,
        int[] effectiveBands,
        int binCount,
        CancellationToken cancellationToken)
    {
        try
        {
            var distinctBands = effectiveBands.Distinct().ToArray();

            await using var batchCommand = connection.CreateCommand();
            batchCommand.CommandText = $"""
                SELECT b.band,
                       (h).min   AS bin_min,
                       (h).max   AS bin_max,
                       (h).count AS bin_count
                FROM (
                    SELECT {_blocks.All("rd")} AS raster
                    FROM {_rasterDataTable} rd
                    WHERE rd.layer_id = @layerId AND rd.id = @rasterId
                    OFFSET 0
                ) r
                CROSS JOIN unnest(@bands) WITH ORDINALITY AS b(band, ord)
                CROSS JOIN LATERAL ST_Histogram(r.raster, b.band, @binCount, false) AS h
                ORDER BY b.ord
                """;
            AddParameter(batchCommand, "@layerId", layerId);
            AddParameter(batchCommand, "@rasterId", rasterId);
            AddParameter(batchCommand, "@bands", distinctBands);
            AddParameter(batchCommand, "@binCount", binCount);

            // Each band collects its bins as it streams from the reader. We key by band
            // so we cope with PostGIS returning rows in the LATERAL-join order.
            var bandBuckets = new Dictionary<int, (List<long> Counts, double Min, double Max)>(distinctBands.Length);

            await using var batchReader = await batchCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await batchReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var band = batchReader.GetInt32(0);
                var binMin = batchReader.IsDBNull(1) ? double.NaN : batchReader.GetDouble(1);
                var binMax = batchReader.IsDBNull(2) ? double.NaN : batchReader.GetDouble(2);
                var count = batchReader.IsDBNull(3) ? 0L :
                    batchReader.GetValue(3) switch
                    {
                        long longValue => longValue,
                        int intValue => (long)intValue,
                        _ => Convert.ToInt64(batchReader.GetValue(3), System.Globalization.CultureInfo.InvariantCulture)
                    };

                if (!bandBuckets.TryGetValue(band, out var bucket))
                {
                    bucket = (new List<long>(binCount), double.IsNaN(binMin) ? 0 : binMin, 0);
                }

                bucket.Counts.Add(count);
                if (!double.IsNaN(binMax))
                {
                    bucket = (bucket.Counts, bucket.Min, binMax);
                }
                bandBuckets[band] = bucket;
            }

            var results = new RasterHistogram[effectiveBands.Length];
            for (var i = 0; i < effectiveBands.Length; i++)
            {
                var band = effectiveBands[i];
                results[i] = bandBuckets.TryGetValue(band, out var bucket) && bucket.Counts.Count > 0
                    ? new RasterHistogram
                    {
                        Band = band,
                        BinCount = bucket.Counts.Count,
                        Min = bucket.Min,
                        Max = bucket.Max,
                        Counts = bucket.Counts.ToArray(),
                    }
                    : new RasterHistogram
                    {
                        Band = band,
                        BinCount = 0,
                        Min = 0,
                        Max = 0,
                        Counts = Array.Empty<long>(),
                    };
            }

            return results;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            PostgresRasterLog.HistogramBatchFallback(_logger, ex, layerId, rasterId);
            return null;
        }
    }

    public async Task<RasterZonalStatisticsRow[]> ComputeZonalStatisticsAsync(
        int layerId,
        long rasterId,
        int zonesLayerId,
        int band,
        IReadOnlyList<string> statistics,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statistics);
        if (band < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(band), band, "Band index must be >= 1.");
        }

        // Dedupe + canonicalize (lowercase) stat names, preserving caller order for output keys.
        var requestedStats = new List<string>(statistics.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in statistics)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException("Statistic name cannot be null or whitespace.", nameof(statistics));
            }

            var normalized = raw.Trim().ToLowerInvariant();
            if (!_allowedZonalStatistics.Contains(normalized))
            {
                throw new ArgumentException($"Unsupported zonal statistic '{raw}'. Allowed values: {string.Join(", ", _allowedZonalStatistics)}.", nameof(statistics));
            }

            if (seen.Add(normalized))
            {
                requestedStats.Add(normalized);
            }
        }

        if (requestedStats.Count == 0)
        {
            throw new ArgumentException("At least one statistic must be requested.", nameof(statistics));
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Require an existing source raster before running the zonal query so missing
        // rasters surface as a first-class error rather than silently becoming zero-count
        // rows per zone. See IRasterStore.ComputeZonalStatisticsAsync contract.
        int rasterSrid;
        await using (var sridCommand = connection.CreateCommand())
        {
            sridCommand.CommandText = $"""
                SELECT srid
                FROM {_rasterDataTable}
                WHERE layer_id = @layerId AND id = @rasterId
                """;
            AddParameter(sridCommand, "@layerId", layerId);
            AddParameter(sridCommand, "@rasterId", rasterId);

            var sridScalar = await sridCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (sridScalar is null || sridScalar is DBNull)
            {
                PostgresRasterLog.RasterNotFound(_logger, layerId, rasterId);
                throw new InvalidOperationException(
                    $"Raster {rasterId} was not found in layer {layerId}.");
            }

            rasterSrid = Convert.ToInt32(sridScalar, System.Globalization.CultureInfo.InvariantCulture);
        }

        // Reject rasters with an unknown CRS up front: ST_Transform(geometry, 0) aborts
        // the whole query in PostGIS, so surface this as a controlled error instead.
        if (rasterSrid <= 0)
        {
            throw new InvalidOperationException(
                $"Raster {rasterId} in layer {layerId} has unknown SRID ({rasterSrid}); assign a CRS before computing zonal statistics.");
        }

        await using var command = connection.CreateCommand();
        // Normalize each zone geometry to the raster SRID up front (reject zones with
        // unknown SRIDs explicitly) so ST_Intersects and ST_Clip operate on matched
        // coordinate systems. CROSS JOIN guarantees one row per zone only after the
        // source raster existence check above.
        command.CommandText = $"""
            WITH src AS (
                SELECT id, srid, scale_x, scale_y, skew_x, skew_y, convex_hull
                FROM {_rasterDataTable}
                WHERE layer_id = @layerId AND id = @rasterId
            ),
            zones AS (
                SELECT objectid,
                       CASE
                           WHEN ST_SRID(geometry) = @rasterSrid THEN geometry
                           ELSE ST_Transform(geometry, @rasterSrid)
                       END AS geometry
                FROM {_featuresTable}
                WHERE layer_id = @zonesLayerId
                  AND geometry IS NOT NULL
                  AND ST_SRID(geometry) > 0
            ),
            zone_stats AS MATERIALIZED (
                SELECT z.objectid AS zone_id,
                       CASE WHEN NOT ST_Intersects(r.convex_hull, z.geometry)
                            THEN NULL
                            ELSE ST_SummaryStats(ST_Clip({_blocks.NativeWindow("r", "z.geometry")}, z.geometry, TRUE), @band)
                       END AS stats
                FROM zones z
                CROSS JOIN src r
            )
            SELECT zone_id,
                   COALESCE((stats).count, 0)::bigint AS pixel_count,
                   (stats).sum        AS sum_val,
                   (stats).mean       AS mean_val,
                   (stats).min        AS min_val,
                   (stats).max        AS max_val,
                   (stats).stddev     AS stddev_val
            FROM zone_stats
            ORDER BY zone_id
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterId", rasterId);
        AddParameter(command, "@zonesLayerId", zonesLayerId);
        AddParameter(command, "@band", band);
        AddParameter(command, "@rasterSrid", rasterSrid);

        var rows = new List<RasterZonalStatisticsRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var zoneId = reader.GetInt64(0);
            var pixelCount = reader.GetInt64(1);
            var sumVal = reader.IsDBNull(2) ? (double?)null : reader.GetDouble(2);
            var meanVal = reader.IsDBNull(3) ? (double?)null : reader.GetDouble(3);
            var minVal = reader.IsDBNull(4) ? (double?)null : reader.GetDouble(4);
            var maxVal = reader.IsDBNull(5) ? (double?)null : reader.GetDouble(5);
            var stddevVal = reader.IsDBNull(6) ? (double?)null : reader.GetDouble(6);

            var stats = new Dictionary<string, double?>(requestedStats.Count, StringComparer.Ordinal);
            foreach (var name in requestedStats)
            {
                stats[name] = name switch
                {
                    "count" => pixelCount,
                    "sum" => sumVal,
                    "mean" => meanVal,
                    "min" => minVal,
                    "max" => maxVal,
                    "stddev" => stddevVal,
                    "variance" => stddevVal.HasValue ? stddevVal.Value * stddevVal.Value : (double?)null,
                    _ => null,
                };
            }

            rows.Add(new RasterZonalStatisticsRow
            {
                ZoneFeatureId = zoneId,
                Band = band,
                PixelCount = pixelCount,
                Stats = stats,
            });
        }

        PostgresRasterLog.ZonalStatisticsComputed(_logger, layerId, rasterId, zonesLayerId, band, rows.Count);
        return rows.ToArray();
    }

    public async Task<RasterInfo[]> ListRastersAsync(int layerId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {RasterHeaderSelectColumns()}
            FROM {_rasterDataTable}
            WHERE layer_id = @layerId
            ORDER BY COALESCE(acquisition_date, created_at) DESC, created_at DESC, id DESC
            """;
        AddParameter(command, "@layerId", layerId);

        var rasters = await ReadUnlessRasterStorageMissingAsync(
            connection, () => ReadRasterInfosAsync(command, cancellationToken), cancellationToken).ConfigureAwait(false) ?? [];

        PostgresRasterLog.RasterListRetrieved(_logger, layerId, rasters.Length);
        return rasters;
    }

    private static async Task<RasterInfo[]> ReadRasterInfosAsync(DbCommand command, CancellationToken cancellationToken)
    {
        var rasters = new List<RasterInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var ordinals = RasterInfoOrdinals.Resolve(reader);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rasters.Add(ReadRasterInfo(reader, ordinals));
        }

        return rasters.ToArray();
    }

    public async Task<IReadOnlyDictionary<long, RasterSensorMetadata>> GetSensorMetadataAsync(
        IReadOnlyCollection<long> rasterIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rasterIds);
        if (rasterIds.Count == 0)
        {
            return EmptySensorMetadata;
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT raster_data_id, sensor_name, camera_model,
                   interior_orientation::text AS interior_orientation,
                   exterior_orientation::text AS exterior_orientation,
                   rpc::text AS rpc,
                   dem_source, created_at
            FROM {_rasterSensorMetadataTable}
            WHERE raster_data_id = ANY(@rasterIds)
            """;
        AddParameter(command, "@rasterIds", rasterIds.ToArray());

        var result = new Dictionary<long, RasterSensorMetadata>(rasterIds.Count);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var idOrd = reader.GetOrdinal("raster_data_id");
            var sensorNameOrd = reader.GetOrdinal("sensor_name");
            var cameraModelOrd = reader.GetOrdinal("camera_model");
            var interiorOrd = reader.GetOrdinal("interior_orientation");
            var exteriorOrd = reader.GetOrdinal("exterior_orientation");
            var rpcOrd = reader.GetOrdinal("rpc");
            var demOrd = reader.GetOrdinal("dem_source");
            var createdOrd = reader.GetOrdinal("created_at");

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetInt64(idOrd);
                result[id] = new RasterSensorMetadata
                {
                    RasterDataId = id,
                    SensorName = reader.IsDBNull(sensorNameOrd) ? null : reader.GetString(sensorNameOrd),
                    CameraModel = reader.IsDBNull(cameraModelOrd) ? null : reader.GetString(cameraModelOrd),
                    InteriorOrientationJson = reader.IsDBNull(interiorOrd) ? null : reader.GetString(interiorOrd),
                    ExteriorOrientationJson = reader.IsDBNull(exteriorOrd) ? null : reader.GetString(exteriorOrd),
                    RpcJson = reader.IsDBNull(rpcOrd) ? null : reader.GetString(rpcOrd),
                    DemSource = reader.IsDBNull(demOrd) ? null : reader.GetString(demOrd),
                    CreatedAt = reader.GetDateTime(createdOrd),
                };
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Companion table not provisioned on this deployment: degrade gracefully to the
            // no-sensor-metadata path rather than failing the read.
            PostgresRasterLog.SensorMetadataTableMissing(_logger, ex);
            return EmptySensorMetadata;
        }

        return result;
    }

    public async Task<int?> GetRasterLayerIdAsync(long rasterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT layer_id
            FROM {_rasterDataTable}
            WHERE id = @rasterId
            """;
        AddParameter(command, "@rasterId", rasterId);

        var result = await ReadUnlessRasterStorageMissingAsync(
            connection, () => command.ExecuteScalarAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        return result is null or DBNull ? null : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    public async Task<bool> DeleteRasterAsync(int layerId, long rasterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // raster_statistics, raster_tiles, and raster_sensor_metadata all FK to raster_data
        // with ON DELETE CASCADE, so a single delete removes the dependent rows atomically.
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DELETE FROM {_rasterDataTable}
            WHERE layer_id = @layerId AND id = @rasterId
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterId", rasterId);

        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected > 0)
        {
            PostgresRasterLog.RasterDeleted(_logger, layerId, rasterId);
        }
        else
        {
            PostgresRasterLog.RasterNotFound(_logger, layerId, rasterId);
        }

        return affected > 0;
    }

    public async Task<RasterInfo?> UpdateRasterMetadataAsync(
        int layerId,
        long rasterId,
        RasterMetadataUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!update.HasAnyChange)
        {
            // Nothing to change; return the current row (or null when absent).
            return await GetRasterInfoAsync(layerId, rasterId, cancellationToken).ConfigureAwait(false);
        }

        var setClauses = new List<string>();
        var parameters = new List<(string Name, object? Value)>();

        if (update.Name is { } name)
        {
            setClauses.Add("name = @name");
            parameters.Add(("@name", name));
        }

        if (update.Description.IsSet)
        {
            setClauses.Add("description = @description");
            parameters.Add(("@description", update.Description.Value));
        }

        if (update.AcquisitionDate.IsSet)
        {
            setClauses.Add("acquisition_date = @acquisitionDate");
            parameters.Add(("@acquisitionDate", update.AcquisitionDate.Value?.UtcDateTime));
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {_rasterDataTable}
            SET {string.Join(", ", setClauses)}
            WHERE layer_id = @layerId AND id = @rasterId
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterId", rasterId);
        foreach (var (parameterName, value) in parameters)
        {
            AddNullableParameter(command, parameterName, value);
        }

        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected == 0)
        {
            PostgresRasterLog.RasterNotFound(_logger, layerId, rasterId);
            return null;
        }

        PostgresRasterLog.RasterMetadataUpdated(_logger, layerId, rasterId);
        return await GetRasterInfoAsync(layerId, rasterId, cancellationToken).ConfigureAwait(false);
    }

    private static readonly IReadOnlyDictionary<long, RasterSensorMetadata> EmptySensorMetadata =
        new Dictionary<long, RasterSensorMetadata>();

    // =============================================================================
    // Private helpers
    // =============================================================================

    // The request's source expression is built over mosaic_source.pixels, the blocks named by
    // its Pixels expression.
    private string BuildMosaicSourceSelect(MosaicSourceRequest request)
    {
        var sourceRasterExpr = request.SourceRasterExpression;
        var ordering = request.Ordering;
        var attributeSort = request.AttributeSort;
        // esriMosaicSeamline: clip each raster to its persisted seamline (cutline) before
        // the union so a contested pixel is resolved by the per-raster seamline geometry rather
        // than ordering alone. A raster without a seamline row contributes its full pixels
        // (COALESCE to the raw clip expression). Other orderings read the raster pixels directly.
        var seamlineRequested = ordering == RasterMosaicOrdering.Seamline;
        var (joins, sourceSelectExpr) = seamlineRequested
            ? ($"LEFT JOIN {_rasterFootprintsTable} fp ON fp.raster_data_id = rd.id",
               // The seamline geometry carries its own SRID; transform it into the raster SRID so
               // the clip aligns. The seamline column name is a compile-time constant.
               $"CASE WHEN fp.seamline IS NOT NULL " +
               $"THEN ST_Clip({sourceRasterExpr}, ST_Transform(ST_SetSRID(fp.seamline, fp.srid), rd.srid)) " +
               $"ELSE {sourceRasterExpr} END")
            : (string.Empty, sourceRasterExpr);

        // esriMosaicAttribute over a non-date attribute needs the allowlisted attribute column
        // projected into the source CTE so the union's ORDER BY can reference it. The column name
        // is strictly allowlisted upstream (never caller free text). 'id' is already projected, so
        // skip the extra projection to avoid a duplicate column.
        var attributeProjection = ordering == RasterMosaicOrdering.Attribute
            && attributeSort is { } sort
            && !string.Equals(sort.Column, "id", StringComparison.OrdinalIgnoreCase)
            ? $",\n                       rd.{sort.Column} AS {sort.Column}"
            : string.Empty;

        // esriMosaicNadir: the union's ORDER BY references an off_nadir column, so project
        // the off-nadir angle from the per-raster sensor metadata into the source CTE. The angle
        // lives in the exterior_orientation JSONB payload (offNadirAngle / off_nadir_angle); a LEFT
        // JOIN keeps rasters without a sensor row (their off_nadir is NULL and ranks last). The
        // JSONB keys are compile-time constants, never caller free text. Nadir and seamline ordering
        // are mutually exclusive.
        var nadirRequested = ordering == RasterMosaicOrdering.Nadir;
        if (nadirRequested)
        {
            joins = $"LEFT JOIN {_rasterSensorMetadataTable} sm ON sm.raster_data_id = rd.id";
        }

        var nadirProjection = nadirRequested
            ? ",\n                       NULLIF(COALESCE(sm.exterior_orientation->>'offNadirAngle', sm.exterior_orientation->>'off_nadir_angle'), '')::double precision AS off_nadir"
            : string.Empty;

        return $"""
            SELECT {sourceSelectExpr} AS rast,
                   rd.id AS id,
                   rd.created_at AS created_at,
                   COALESCE(rd.acquisition_date, rd.created_at) AS effective_acquisition{attributeProjection}{nadirProjection}
            FROM {_rasterDataTable} rd
            {joins},
                 LATERAL (SELECT {request.Pixels} AS pixels) AS mosaic_source
            WHERE rd.layer_id = @layerId
              AND rd.id IN (SELECT raster_id FROM requested)
            """;
    }

    private static string CreateMosaicAggregateExpression(
        RasterMergeStrategy mergeStrategy,
        RasterMosaicOrdering ordering = RasterMosaicOrdering.AcquisitionNewest,
        RasterMosaicAttributeSort? attributeSort = null)
        => CreateMosaicAggregateExpression(
            mergeStrategy,
            new RasterMosaicExpressionOptions
            {
                Ordering = ordering,
                AttributeSort = attributeSort
            });

    private static string CreateMosaicAggregateExpression(
        RasterMergeStrategy mergeStrategy,
        RasterMosaicExpressionOptions options)
        // Every mosaic query in this store unions the rows of its `source` CTE. Layers may mix
        // native resolutions or grid origins, so each input is put on one shared grid first;
        // aligned inputs pass through unchanged.
        => RasterMosaicSql.CreateMosaicAggregateExpression(
            mergeStrategy,
            options with { AlignToSourceCte = "source" });

    private static async Task<byte[]> ReadExportDataAsync(DbDataReader reader, int dataOrdinal, CancellationToken cancellationToken)
        => await reader.IsDBNullAsync(dataOrdinal, cancellationToken).ConfigureAwait(false)
            ? Array.Empty<byte>()
            : await reader.GetFieldValueAsync<byte[]>(dataOrdinal, cancellationToken).ConfigureAwait(false);

    private static async Task<RasterExtent?> ReadOptionalExtentAsync(DbDataReader reader, int? srid, CancellationToken cancellationToken)
    {
        var xmin = await ReadOptionalDoubleAsync(reader, reader.GetOrdinal("xmin"), cancellationToken).ConfigureAwait(false);
        var ymin = await ReadOptionalDoubleAsync(reader, reader.GetOrdinal("ymin"), cancellationToken).ConfigureAwait(false);
        var xmax = await ReadOptionalDoubleAsync(reader, reader.GetOrdinal("xmax"), cancellationToken).ConfigureAwait(false);
        var ymax = await ReadOptionalDoubleAsync(reader, reader.GetOrdinal("ymax"), cancellationToken).ConfigureAwait(false);
        return xmin is null || ymin is null || xmax is null || ymax is null
            ? null
            : new RasterExtent { XMin = xmin.Value, YMin = ymin.Value, XMax = xmax.Value, YMax = ymax.Value, Srid = srid };
    }

    private static async Task<double?> ReadOptionalDoubleAsync(DbDataReader reader, int ordinal, CancellationToken cancellationToken)
        => await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false)
            ? null
            : await reader.GetFieldValueAsync<double>(ordinal, cancellationToken).ConfigureAwait(false);

    private static async Task<DbDataReader> ExecuteRasterExportReaderAsync(
        DbCommand command,
        CancellationToken cancellationToken)
    {
        try
        {
            // Sequential access streams the encoded raster column instead of buffering the whole row;
            // readers consume columns in SELECT order.
            return await command.ExecuteReaderAsync(
                CommandBehavior.SequentialAccess | CommandBehavior.SingleRow,
                cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (
            ex.SqlState == "XX000" &&
            ex.MessageText.Contains("Could not load the output GDAL driver", StringComparison.OrdinalIgnoreCase))
        {
            // GDAL export drivers can be absent or disabled by server configuration.
            // That is an unavailable output format, not a retryable database outage.
            throw new NotSupportedException(
                "The requested raster export format is not available on this server.", ex);
        }
    }

    private static async Task<(string EffectiveFormat, string CreationOptionsClause)> ResolveCogOptionsAsync(
        DbConnection connection,
        int blockSize,
        bool includeOverviewResampling,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM ST_GDALDrivers() WHERE short_name = 'COG' AND can_write LIMIT 1";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            throw new NotSupportedException("A writable GDAL COG driver is required for COG export.");
        }

        var options = $"'COMPRESS=DEFLATE', 'BLOCKSIZE={blockSize}'";
        if (includeOverviewResampling)
        {
            options += ", 'OVERVIEW_RESAMPLING=NEAREST'";
        }

        return ("COG", $", ARRAY[{options}]");
    }

    private async Task<int?> ReadRasterSridAsync(
        DbConnection connection,
        int layerId,
        long rasterId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT srid
            FROM {_rasterDataTable}
            WHERE layer_id = @layerId AND id = @rasterId
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterId", rasterId);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private async Task<int?> ReadUniformRasterSridAsync(
        DbConnection connection,
        int layerId,
        long[] rasterIds,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT MIN(srid), COUNT(DISTINCT srid)
            FROM {_rasterDataTable}
            WHERE layer_id = @layerId AND id = ANY(@rasterIds)
            """;
        AddParameter(command, "@layerId", layerId);
        AddParameter(command, "@rasterIds", rasterIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            || reader.IsDBNull(0)
            || Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture) != 1)
        {
            return null;
        }

        return reader.GetInt32(0);
    }

    private static async Task<bool> ReadIdentifyRowAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (DatumGridException.IsMissingGrid(ex))
        {
            throw DatumGridException.MissingGrid(ex);
        }
    }

    private static async Task<DbDataReader> ExecuteIdentifyReaderAsync(
        DbCommand command,
        CancellationToken cancellationToken)
    {
        try
        {
            return await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (DatumGridException.IsMissingGrid(ex))
        {
            throw DatumGridException.MissingGrid(ex);
        }
    }

    private static void AddParameter(DbCommand command, string name, object value)
        => command.AddParameter(name, value);

    private static void AddNullableParameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
