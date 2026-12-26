// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresElevationService : IElevationService
{
    private const int DefaultPointSrid = 4326;
    private const int Wgs84Srid = 4326;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ICrsRegistry _crsRegistry;
    private readonly IRasterStore _rasterStore;
    private readonly ILogger<PostgresElevationService> _logger;
    private readonly string _rasterDataTable;
    private readonly RasterBlockSql _blocks;

    public PostgresElevationService(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ICrsRegistry crsRegistry,
        IRasterStore rasterStore,
        ILogger<PostgresElevationService> logger,
        string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _crsRegistry = crsRegistry ?? throw new ArgumentNullException(nameof(crsRegistry));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _rasterDataTable = SchemaSearchPath.QualifyTable("raster_data", schemaName);
        _blocks = new RasterBlockSql(schemaName);
    }

    public async Task<ElevationPointResult> QueryPointAsync(
        int layerId,
        double x,
        double y,
        int? srid,
        RasterMergeStrategy mergeStrategy,
        CancellationToken cancellationToken = default)
    {
        var resolvedSrid = srid ?? DefaultPointSrid;
        var pointWkb = BuildPointWkb(x, y);
        var (sourceMetadata, rasterIds) = await ResolveSourceAndIntersectingRastersAsync(
            new RasterSelectionRequest { LayerId = layerId, GeometryWkb = pointWkb, GeometrySrid = resolvedSrid },
            cancellationToken).ConfigureAwait(false);

        if (rasterIds.Length == 0)
        {
            PostgresElevationLog.ElevationPointQueried(_logger, layerId, x, y, resolvedSrid, 0, noData: true);
            return new ElevationPointResult
            {
                Elevation = null,
                NoData = true,
                OutOfBounds = true,
                LayerId = layerId,
                RasterIds = Array.Empty<long>(),
                X = x,
                Y = y,
                QuerySrid = resolvedSrid,
                SourceSrid = sourceMetadata.SourceSrid,
                PixelType = sourceMetadata.PixelType,
                NoDataValue = sourceMetadata.NoDataValue,
                VerticalUnit = sourceMetadata.VerticalUnit,
                VerticalDatum = sourceMetadata.VerticalDatum
            };
        }

        var pixel = await _rasterStore.IdentifyMosaicAsync(
            layerId,
            rasterIds,
            mergeStrategy,
            x,
            y,
            resolvedSrid,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        double? elevation = null;
        if (pixel.HasData && pixel.BandValues.TryGetValue(1, out var raw) && raw is double value && double.IsFinite(value))
        {
            elevation = value;
        }

        var noData = !elevation.HasValue;
        PostgresElevationLog.ElevationPointQueried(_logger, layerId, x, y, resolvedSrid, rasterIds.Length, noData);

        return new ElevationPointResult
        {
            Elevation = elevation,
            NoData = noData,
            OutOfBounds = false,
            LayerId = layerId,
            RasterIds = rasterIds,
            X = x,
            Y = y,
            QuerySrid = resolvedSrid,
            SourceSrid = sourceMetadata.SourceSrid,
            PixelType = sourceMetadata.PixelType,
            NoDataValue = sourceMetadata.NoDataValue,
            VerticalUnit = sourceMetadata.VerticalUnit,
            VerticalDatum = sourceMetadata.VerticalDatum
        };
    }

    internal string ProfilePixels()
        => _blocks.NativeWindow("rd", "sample_extent.geom");

    internal string BuildProfileSql(RasterMergeStrategy mergeStrategy)
    {
        var aggregateExpression = RasterMosaicSql.CreateMosaicAggregateExpression(mergeStrategy);
        return $"""
            WITH {ProfileLineCtes()},
            {ProfileSampleBoundsCtes()},
            {ProfileSourceCtes(aggregateExpression)}
            SELECT pts.idx,
                   pts.dist_m,
                   pts.line_length_m,
                   ST_Value(
                       merged.rast,
                       1,
                       ST_Transform(ST_SetSRID(pts.geom_4326, {Wgs84Srid}), ST_SRID(merged.rast))
                   ) AS elev
            FROM pts CROSS JOIN merged
            ORDER BY pts.idx
            """;
    }

    private string ProfileLineCtes() => $"""
            line_in AS (
                SELECT ST_GeomFromWKB(@lineWkb, @lineSrid) AS geom_in
            ),
            line_4326 AS (
                SELECT CASE
                           WHEN @lineSrid = {Wgs84Srid} THEN geom_in
                           ELSE ST_Transform(geom_in, {Wgs84Srid})
                       END AS geom
                FROM line_in
            ),
            line_g AS (
                SELECT geom, geom::geography AS geog FROM line_4326
            ),
            params AS (
                SELECT geom,
                       geog,
                       ST_Length(geog) AS len_m,
                       {ResolvedSampleCountExpression} AS n_samples
                FROM line_g
            ),
            fracs AS (
                SELECT n,
                       CASE WHEN params.n_samples > 1
                            THEN n / (params.n_samples - 1)::float
                            ELSE 0
                       END AS frac
                FROM params CROSS JOIN generate_series(0, params.n_samples - 1) AS gs(n)
            ),
            pts AS (
                SELECT fracs.n AS idx,
                       fracs.frac * params.len_m AS dist_m,
                       params.len_m AS line_length_m,
                       ST_LineInterpolatePoint(params.geog, fracs.frac, true)::geometry AS geom_4326
                FROM fracs CROSS JOIN params
            )
            """;

    private string ProfileSampleBoundsCtes() => $"""
            requested AS (
                SELECT unnest(@rasterIds) AS raster_id
            ),
            raster_srids AS MATERIALIZED (
                SELECT DISTINCT rd.srid
                FROM {_rasterDataTable} rd
                WHERE rd.layer_id = @layerId
                  AND rd.id IN (SELECT raster_id FROM requested)
            ),
            pts_in_srid AS MATERIALIZED (
                SELECT raster_srids.srid,
                       CASE
                           WHEN raster_srids.srid = {Wgs84Srid} THEN ST_SetSRID(pts.geom_4326, {Wgs84Srid})
                           ELSE ST_Transform(ST_SetSRID(pts.geom_4326, {Wgs84Srid}), raster_srids.srid)
                       END AS geom
                FROM pts CROSS JOIN raster_srids
            ),
            sample_bounds AS MATERIALIZED (
                SELECT rd.id,
                       ST_Envelope(ST_Collect(p.geom)) AS geom
                FROM {_rasterDataTable} rd
                JOIN pts_in_srid p
                  ON p.srid = rd.srid
                 AND ST_Intersects(
                         rd.convex_hull,
                         ST_Expand(
                             p.geom,
                             GREATEST(
                                 abs(COALESCE(rd.scale_x, 0)) + abs(COALESCE(rd.skew_x, 0)),
                                 abs(COALESCE(rd.scale_y, 0)) + abs(COALESCE(rd.skew_y, 0))) * 2))
                WHERE rd.layer_id = @layerId
                  AND rd.id IN (SELECT raster_id FROM requested)
                GROUP BY rd.id
            )
            """;

    private string ProfileSourceCtes(string aggregateExpression) => $"""
            source AS (
                SELECT {ProfilePixels()} AS rast,
                       rd.id,
                       rd.created_at,
                       COALESCE(rd.acquisition_date, rd.created_at) AS effective_acquisition
                FROM {_rasterDataTable} rd
                JOIN sample_bounds sample_extent ON sample_extent.id = rd.id
                WHERE rd.layer_id = @layerId
                  AND rd.id IN (SELECT raster_id FROM requested)
            ),
            merged AS (
                SELECT {aggregateExpression} AS rast
                FROM source
                WHERE rast IS NOT NULL
            )
            """;

    public async Task<ElevationProfileResult> QueryProfileAsync(
        int layerId,
        byte[] lineWkb,
        int lineSrid,
        ProfileSamplingOptions options,
        RasterMergeStrategy mergeStrategy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lineWkb);

        if (options.MaxSampleCount < 2)
        {
            throw new ArgumentException("MaxSampleCount must be at least 2.", nameof(options));
        }

        if (options.SampleCount.HasValue && options.SampleCount.Value < 2)
        {
            throw new ArgumentException("SampleCount must be at least 2 when supplied.", nameof(options));
        }

        var (sourceMetadata, rasterIds) = await ResolveSourceAndIntersectingRastersAsync(
            new RasterSelectionRequest { LayerId = layerId, GeometryWkb = lineWkb, GeometrySrid = lineSrid },
            cancellationToken).ConfigureAwait(false);

        var samples = new List<ElevationSample>(Math.Min(options.MaxSampleCount, options.SampleCount ?? options.DefaultSampleCount));
        var allNoData = true;
        var lineLength = 0d;

        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        if (rasterIds.Length == 0)
        {
            command.CommandText = $"""
                WITH line_in AS (
                    SELECT ST_GeomFromWKB(@lineWkb, @lineSrid) AS geom_in
                ),
                line_4326 AS (
                    SELECT CASE
                               WHEN @lineSrid = {Wgs84Srid} THEN geom_in
                               ELSE ST_Transform(geom_in, {Wgs84Srid})
                           END AS geom
                    FROM line_in
                ),
                line_g AS (
                    SELECT geom, geom::geography AS geog FROM line_4326
                ),
                params AS (
                    SELECT geog,
                           ST_Length(geog) AS len_m,
                           {ResolvedSampleCountExpression} AS n_samples
                    FROM line_g
                ),
                fracs AS (
                    SELECT n,
                           CASE WHEN params.n_samples > 1
                                THEN n / (params.n_samples - 1)::float
                                ELSE 0
                           END AS frac
                    FROM params CROSS JOIN generate_series(0, params.n_samples - 1) AS gs(n)
                )
                SELECT fracs.n,
                       fracs.frac * params.len_m AS dist_m,
                       params.len_m
                FROM fracs CROSS JOIN params
                ORDER BY fracs.n
                """;
            AddProfileSqlParameters(command, lineWkb, lineSrid, options);

            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var dist = reader.IsDBNull(1) ? 0.0 : reader.GetDouble(1);
                    if (!reader.IsDBNull(2))
                    {
                        lineLength = Math.Max(lineLength, reader.GetDouble(2));
                    }

                    samples.Add(new ElevationSample
                    {
                        DistanceMeters = dist,
                        Elevation = null,
                        NoData = true
                    });
                }
            }

            if (samples.Count == 0)
            {
                samples.Add(new ElevationSample { DistanceMeters = 0, Elevation = null, NoData = true });
                samples.Add(new ElevationSample { DistanceMeters = lineLength, Elevation = null, NoData = true });
            }

            PostgresElevationLog.ElevationProfileQueried(
                _logger,
                layerId,
                samples.Count,
                lineLength,
                rasterCount: 0,
                allNoData: true);

            return new ElevationProfileResult
            {
                Samples = samples.ToArray(),
                LineLengthMeters = lineLength,
                SampleCount = samples.Count,
                LayerId = layerId,
                RasterIds = rasterIds,
                SourceSrid = sourceMetadata.SourceSrid,
                PixelType = sourceMetadata.PixelType,
                NoDataValue = sourceMetadata.NoDataValue,
                VerticalUnit = sourceMetadata.VerticalUnit,
                VerticalDatum = sourceMetadata.VerticalDatum,
                IsAllNoData = true
            };
        }

        command.CommandText = BuildProfileSql(mergeStrategy);
        AddProfileSqlParameters(command, lineWkb, lineSrid, options);
        command.AddParameter("@layerId", layerId);
        command.AddParameter("@rasterIds", rasterIds);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var dist = reader.IsDBNull(1) ? 0.0 : reader.GetDouble(1);
                if (!reader.IsDBNull(2))
                {
                    lineLength = Math.Max(lineLength, reader.GetDouble(2));
                }

                double? elev = reader.IsDBNull(3) ? null : reader.GetDouble(3);
                if (elev.HasValue && !double.IsFinite(elev.Value))
                {
                    elev = null;
                }

                if (elev.HasValue)
                {
                    allNoData = false;
                }

                samples.Add(new ElevationSample
                {
                    DistanceMeters = dist,
                    Elevation = elev,
                    NoData = !elev.HasValue
                });
            }
        }
        catch (PostgresException exception) when (IsRasterAlignmentFailure(exception))
        {
            throw new ElevationQueryException(
                ElevationFailureKind.MisalignedMosaic,
                "Elevation analysis cannot combine the selected rasters because their pixel grids are not aligned. Reproject or resample the dataset to a common pixel size, origin, and skew before retrying.");
        }

        if (samples.Count == 0)
        {
            // Defensive: profile with mosaic merge produced no rows. Return a
            // deterministic 2-sample no-data response rather than an empty list.
            samples.Add(new ElevationSample { DistanceMeters = 0, Elevation = null, NoData = true });
            samples.Add(new ElevationSample { DistanceMeters = lineLength, Elevation = null, NoData = true });
            allNoData = true;
        }

        PostgresElevationLog.ElevationProfileQueried(
            _logger,
            layerId,
            samples.Count,
            lineLength,
            rasterIds.Length,
            allNoData);

        return new ElevationProfileResult
        {
            Samples = samples.ToArray(),
            LineLengthMeters = lineLength,
            SampleCount = samples.Count,
            LayerId = layerId,
            RasterIds = rasterIds,
            SourceSrid = sourceMetadata.SourceSrid,
            PixelType = sourceMetadata.PixelType,
            NoDataValue = sourceMetadata.NoDataValue,
            VerticalUnit = sourceMetadata.VerticalUnit,
            VerticalDatum = sourceMetadata.VerticalDatum,
            IsAllNoData = allNoData
        };
    }

    private static void AddProfileSqlParameters(
        System.Data.Common.DbCommand command,
        byte[] lineWkb,
        int lineSrid,
        ProfileSamplingOptions options)
    {
        command.AddParameter("@lineWkb", lineWkb);
        command.AddParameter("@lineSrid", lineSrid);
        command.AddParameter("@sampleCount", (object?)options.SampleCount ?? DBNull.Value);
        command.AddParameter("@interval", (object?)options.IntervalMeters ?? DBNull.Value);
        command.AddParameter("@defaultSampleCount", options.DefaultSampleCount);
        command.AddParameter("@maxSampleCount", options.MaxSampleCount);
    }

    internal static bool IsRasterAlignmentFailure(PostgresException exception)
    {
        const string routine = "rt_raster_from_two_rasters";
        const string alignmentInvariant = "The two rasters provided do not have the same alignment";

        return exception.SqlState == PostgresErrorCodes.InternalError &&
               exception.MessageText.Contains(alignmentInvariant, StringComparison.Ordinal) &&
               (string.Equals(exception.Routine, routine, StringComparison.Ordinal) ||
                exception.MessageText.StartsWith($"{routine}:", StringComparison.Ordinal));
    }

    private static string ResolvedSampleCountExpression =>
        """
        GREATEST(2, LEAST(@maxSampleCount,
            CASE
                WHEN @sampleCount::int IS NOT NULL THEN @sampleCount::int
                WHEN @interval::float8 IS NOT NULL AND @interval::float8 > 0
                    THEN LEAST(
                            @maxSampleCount::float8,
                            CEIL(ST_Length(geog) / @interval::float8) + 1
                         )::int
                ELSE @defaultSampleCount
            END))
        """;

    private async Task ValidateSourceRastersAsync(
        RasterInfo[] rasters,
        CancellationToken cancellationToken)
    {
        int? firstSrid = null;
        foreach (var raster in rasters)
        {
            if (raster.Srid is not > 0)
            {
                throw new ElevationQueryException(
                    ElevationFailureKind.UnsupportedCrs,
                    "One or more source rasters are missing a coordinate reference system (SRID 0 or unset). Re-import the raster with a valid CRS to enable elevation queries.");
            }

            if (!firstSrid.HasValue)
            {
                firstSrid = raster.Srid.Value;
            }
            else if (firstSrid.Value != raster.Srid.Value)
            {
                throw new ElevationQueryException(
                    ElevationFailureKind.UnsupportedCrs,
                    "Elevation queries require a single source coordinate reference system across all rasters in the dataset.");
            }
        }

        var sourceSrid = firstSrid!.Value;
        var supported = await _crsRegistry
            .IsSridSupportedAsync(sourceSrid, cancellationToken)
            .ConfigureAwait(false);
        if (!supported)
        {
            throw new ElevationQueryException(
                ElevationFailureKind.UnsupportedCrs,
                $"Source raster CRS (SRID {sourceSrid}) is not registered or supported by the spatial reference registry.");
        }
    }

    internal static SourceMetadata ResolveSourceMetadata(RasterInfo[] rasters)
    {
        var accumulator = new SourceMetadataAccumulator();
        foreach (var raster in rasters)
        {
            accumulator.Observe(raster);
        }

        return accumulator.ToMetadata();
    }

    private static byte[] BuildPointWkb(double x, double y)
    {
        // 2D POINT WKB (little endian).
        var buffer = new byte[21];
        buffer[0] = 1; // little-endian
        // geometry type = 1 (Point)
        buffer[1] = 0x01;
        buffer[2] = 0x00;
        buffer[3] = 0x00;
        buffer[4] = 0x00;
        BitConverter.TryWriteBytes(buffer.AsSpan(5, 8), x);
        BitConverter.TryWriteBytes(buffer.AsSpan(13, 8), y);
        return buffer;
    }

    internal readonly record struct SourceMetadata
    {
        public int? SourceSrid { get; init; }

        public string? PixelType { get; init; }

        public double? NoDataValue { get; init; }

        public string? VerticalUnit { get; init; }

        public string? VerticalDatum { get; init; }
    }
}
