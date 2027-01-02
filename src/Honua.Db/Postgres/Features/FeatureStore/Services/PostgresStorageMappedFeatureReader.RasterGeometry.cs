// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader : IRasterPointBatchReader
{
    private readonly record struct RasterRows(
        int Capacity, FeatureSelectProjection Projection, Func<NpgsqlDataReader, bool> Add)
    {
        public RasterPointReadState? Points { get; init; }
    }

    public async IAsyncEnumerable<ImmutableArray<Feature>> StreamRasterGeometryBatchesAsync(
        FeatureQuery query,
        int batchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var features = new PooledFeatureBuffer();
        var omittedGeometryCount = 0L;
        var batch = new RasterRows(batchSize, FeatureSelectProjection.RasterGeometry,
            reader =>
            {
                var id = ReadKey(reader);
                var geometry = ReadGeometryBytes(reader, 1);
                if (geometry.Omitted)
                {
                    omittedGeometryCount++;
                }

                features.Add(Feature.Create(id, geometry.Bytes));
                return true;
            });
        try
        {
            await foreach (var count in StreamRasterRowsAsync(query, batch, cancellationToken).ConfigureAwait(false))
            {
                var page = features.ToImmutable(count);
                features.Clear();
                yield return page;
            }
        }
        finally
        {
            ReportOmittedGeometries(omittedGeometryCount, query);
        }
    }

    public async IAsyncEnumerable<int> StreamRasterPointBatchesAsync(
        FeatureQuery query,
        RasterPointBatch batch,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The largest EWKB point includes an SRID and four ordinates. One extra byte
        // distinguishes larger geometries without allocating a buffer for each row.
        var buffer = new byte[1 + 4 + 4 + (4 * sizeof(double)) + 1];
        var state = new RasterPointReadState(batch, buffer, query.OutputSrid ?? _advertisedSrid);
        var rows = new RasterRows(batch.Capacity, FeatureSelectProjection.RasterPoints, reader => ReadRasterPoint(reader, state))
        {
            Points = state
        };
        try
        {
            await foreach (var count in StreamRasterRowsAsync(query, rows, cancellationToken).ConfigureAwait(false))
            {
                yield return count;
            }
        }
        finally
        {
            ReportOmittedGeometries(state.OmittedGeometryCount, query);
        }
    }

    private sealed class RasterPointReadState(RasterPointBatch batch, byte[] buffer, int outputSrid)
    {
        public RasterPointBatch Batch { get; } = batch;

        public byte[] Buffer { get; } = buffer;

        public bool ProjectToWebMercator { get; } = outputSrid == 3857;

        public long OmittedGeometryCount { get; set; }

        public RasterPointWindow? Window { get; set; }
    }

    internal static bool ReadRasterGeometryColumn(DbDataReader reader, byte[] buffer, RasterPointBatch batch)
    {
        var length = (int)reader.GetBytes(1, 0, buffer, 0, buffer.Length);
        if (length == 0)
        {
            return true;
        }

        // DrawStreamedPointsAsync runs only on Point layers; skip larger EWKB rows that hold no points without allocating.
        if (length < buffer.Length)
        {
            batch.AddGeometry(buffer.AsSpan(0, length));
        }
        else if (IsMultiPoint(buffer))
        {
            var multiPoint = new byte[reader.GetBytes(1, 0, null, 0, 0)];
            reader.GetBytes(1, 0, multiPoint, 0, multiPoint.Length);
            batch.AddGeometry(multiPoint);
        }

        return false;
    }

    private static bool IsMultiPoint(ReadOnlySpan<byte> ewkb)
    {
        const uint MultiPointType = 4;
        const uint TypeWithoutDimensionAndSridFlags = 0x0FFF_FFFF;
        const uint IsoDimensionStep = 1000;
        var typeCode = ewkb[1..];
        var type = ewkb[0] == 1
            ? BinaryPrimitives.ReadUInt32LittleEndian(typeCode)
            : BinaryPrimitives.ReadUInt32BigEndian(typeCode);
        return (type & TypeWithoutDimensionAndSridFlags) % IsoDimensionStep == MultiPointType;
    }

    private bool ReadRasterPoint(NpgsqlDataReader reader, RasterPointReadState state)
    {
        ValidateRasterPointKey(reader);
        if (!reader.IsDBNull(1))
        {
            if (ReadRasterGeometryColumn(reader, state.Buffer, state.Batch))
            {
                state.OmittedGeometryCount++;
            }
        }
        else if (!reader.IsDBNull(2))
        {
            var source = reader.GetFieldValue<NpgsqlPoint>(2);
            // Classify in the viewport CRS before projecting either callback's coordinates.
            var (point, exterior) = state.Window?.ResolvePoint(source) ?? (source, null);
            var addPoint = exterior ?? state.Batch.AddPoint;
            if (state.ProjectToWebMercator)
            {
                AddWebMercatorPoint(point, addPoint);
            }
            else
            {
                addPoint(point.X, point.Y);
            }

            return exterior is null;
        }

        return true;
    }

    private static void AddWebMercatorPoint(NpgsqlPoint point, Action<double, double> addPoint)
    {
        // SQL supplies only ordinary WGS84 points within Mercator's latitude limits.
        // Use the spherical PROJ formula so zero latitude stays exactly on the equator.
        const double RadiansPerDegree = Math.PI / 180;
        var x = point.X * RadiansPerDegree * SpatialConstants.EarthRadius;
        var y = Math.Asinh(Math.Tan(point.Y * RadiansPerDegree)) * SpatialConstants.EarthRadius;
        addPoint(x, y);
    }

    private SqlBuilder BuildRasterSelect(FeatureQuery query, FeatureReadOpenOptions options, SmallintComparison? comparison)
    {
        var projection = options.Projection;
        var probeLimit = options.PagingMode == FeatureReadPagingMode.ProbeNextPage;
        var sql = CreateFeatureSelectBuilder((projection, probeLimit), comparison);
        var geometrySelect = BuildGeometrySelect(query, projection);
        if (projection == FeatureSelectProjection.RasterPoints && CanStreamRasterPoints(query))
        {
            if (CanReadNativeRasterPoints(query))
            {
                AppendRasterPointStream(sql, query, (geometrySelect, options.Window));
                return sql;
            }

            if (CanReadMercatorGridPoints(query))
            {
                AppendMercatorPointStream(sql, query, geometrySelect);
                return sql;
            }
        }

        var (key, columns) = projection == FeatureSelectProjection.RasterPoints
            ? (RasterPointKeyCheck, BuildRasterPointColumns(query, geometrySelect))
            : ($"{_primaryKeyColumn}::bigint AS objectid", $"{geometrySelect} AS geometry");
        sql.Append(CultureInfo.InvariantCulture, $"SELECT {key}, {columns}");
        AppendPagedFeatureSource(sql, query, probeLimit);
        return sql;
    }

    private async ValueTask<FeatureQuery> PrepareRasterQueryAsync(
        FeatureQuery query, RasterRows batch, CancellationToken cancellationToken)
    {
        ValidateRasterQuery(query, batch);
        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        if (batch.Points is { Batch.Margin: { } margin } points)
        {
            points.Window = ResolveRasterPointWindow(query, margin);
        }

        return query;
    }

    private async IAsyncEnumerable<int> StreamRasterRowsAsync(
        FeatureQuery query,
        RasterRows batch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        query = await PrepareRasterQueryAsync(query, batch, cancellationToken).ConfigureAwait(false);
        int count;
        await using (var budget = await OpenBudgetedConnectionAsync(query, cancellationToken).ConfigureAwait(false))
        {
            var options = new FeatureReadOpenOptions(FeatureReadPagingMode.Exact, FeatureReadPlanMode.Default, budget?.Lease)
            {
                Projection = batch.Projection,
                Window = batch.Points?.Window
            };
            await using var session = await OpenFeatureReadSessionAsync(query, options, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                count = await ReadRasterRowsAsync(session.Reader!, batch, cancellationToken).ConfigureAwait(false);
                if (count < batch.Capacity)
                {
                    break;
                }
                yield return count;
            }

            await session.DisposeQueryAsync().ConfigureAwait(false);
            if (budget is not null)
            {
                await budget.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // A short page has exhausted the reader. Release its connection slot before drawing it.
        if (count > 0)
        {
            yield return count;
        }
    }

    private static void ValidateRasterQuery(FeatureQuery query, RasterRows batch)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batch.Capacity);
        if (!query.ExcludeAttributes || query.Distinct || query.IncludeReadStateToken || query.SpatialFilter is { ReturnDistance: true })
        {
            throw new NotSupportedException("Raster geometry batches require a geometry-only feature query.");
        }
    }

    private static async ValueTask<int> ReadRasterRowsAsync(
        NpgsqlDataReader reader, RasterRows batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = 0;
        while (count < batch.Capacity && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (batch.Add(reader))
            {
                count++;
            }
            else
            {
                // Buffered exterior rows can continue indefinitely without yielding a page.
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return count;
    }

    private string BuildSelectedGeometryExpression(FeatureQuery query, FeatureSelectProjection projection)
    {
        var shareBounds = projection is FeatureSelectProjection.Default or FeatureSelectProjection.PageWithTotal &&
            query.Limit is > 0 and <= MaxBoundedSpatialPlanLimit && IsLineOrPolygonSource();
        Func<string, string> isFinite = shareBounds
            ? FiniteGeometrySql.IsFiniteWithSharedBounds
            : FiniteGeometrySql.IsFinite;
        var fallback = BuildGeometryExpression(query, query.IncludeM ? FiniteGeometrySql.WithMeasureCheck(isFinite) : isFinite);
        var outputSrid = query.OutputSrid ?? _advertisedSrid;
        if (projection != FeatureSelectProjection.RasterGeometry ||
            !SpatialReferenceExtensions.IsWebMercatorSrid(outputSrid) ||
            !CanReadGeographicPoints(query, SpatialConstants.WebMercatorMaxLatitude))
        {
            return fallback;
        }

        // Exact intersection with this envelope proves a 2D point is finite and needs no clamp.
        // Mixed sources can still contain shapes extending outside it or invalid Z/M ordinates.
        var column = $"{_geometryColumn}::geometry";
        return $"CASE WHEN {IsOrdinaryRasterPoint(column)} THEN ST_Transform({column}, {outputSrid}) ELSE {fallback} END";
    }

    private string IsOrdinaryRasterPoint(string column) =>
        $"ST_GeometryType({column}) = 'ST_Point' AND ST_Zmflag({column}) = 0 AND ST_SRID({column}) = {_storageSrid}";

    private bool CanReadNativeRasterPoints(FeatureQuery query)
    {
        var outputSrid = query.OutputSrid ?? _advertisedSrid;
        return !query.ExcludeGeometry && _geometryColumn is not null && _storageSrid == 4326 &&
               outputSrid is 4326 or 3857 &&
               CanReadGeographicPoints(query, outputSrid == 4326 ? 90 : SpatialConstants.WebMercatorMaxLatitude);
    }

    private bool CanStreamRasterPoints(FeatureQuery query) =>
        query.Limit is null && query.Offset.GetValueOrDefault() == 0 && HasDefaultPlannerOrder(query) &&
        _geometryColumn != "\"__honua_wgs84_point\"" && _primaryKeyColumn != "\"__honua_wgs84_point\"";

    private void AppendRasterPointStream(SqlBuilder sql, FeatureQuery query, (string Geometry, RasterPointWindow? Window) selection)
    {
        var (geometrySelect, window) = selection;
        var filter = query.SpatialFilter!.Value;
        var column = $"{_geometryColumn}::geometry";
        var source = BuildFeatureSource(query, sql);
        var conditions = BuildFilterConditions(sql, query with { SpatialFilter = null });
        var (candidate, point, mixed) = BindRasterWindow(sql, column, filter, window);
        conditions.Add(candidate);

        // OFFSET 0 keeps the point cast below the exact recheck so PostgreSQL can reuse
        // the same coordinates for filtering and drawing. GiST boxes alone round outwards.
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT {RasterPointKeyCheck},
                   CASE WHEN __honua_wgs84_point IS NULL THEN {geometrySelect} END AS geometry,
                   __honua_wgs84_point
            FROM (SELECT {_primaryKeyColumn}, {_geometryColumn},
                         CASE WHEN {IsOrdinaryRasterPoint(column)} THEN ({column})::pg_catalog.point END AS __honua_wgs84_point
                  FROM {source}
            """);
        AppendConditions(sql, conditions, "WHERE");
        sql.Append(CultureInfo.InvariantCulture, $"""

                  OFFSET 0) AS candidates
            WHERE CASE WHEN __honua_wgs84_point IS NULL THEN {mixed} ELSE {point} END
            ORDER BY candidates.{_primaryKeyColumn}
            """);
    }

    private void AppendMercatorPointStream(SqlBuilder sql, FeatureQuery query, string geometrySelect)
    {
        var column = $"{_geometryColumn}::geometry";
        var source = BuildFeatureSource(query, sql);
        var conditions = BuildFilterConditions(sql, query);
        var latitude = DatumTransformSql.WebMercatorMaxLatitudeLiteral;
        var inRange = $"(__honua_wgs84_point)[0] BETWEEN -180 AND 180 AND (__honua_wgs84_point)[1] BETWEEN -{latitude} AND {latitude}";

        // Keep the exact transformed spatial predicate and any row filters on the source.
        // OFFSET 0 prevents PostgreSQL from inlining the point cast into both output columns.
        // Sort before expanding the fallback geometry so the sort carries only source data.
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT {RasterPointKeyCheck},
                   CASE WHEN {inRange} THEN NULL ELSE {geometrySelect} END AS geometry,
                   CASE WHEN {inRange} THEN __honua_wgs84_point END AS __honua_wgs84_point
            FROM (SELECT {_primaryKeyColumn}, {_geometryColumn},
                         CASE WHEN {IsOrdinaryRasterPoint(column)} THEN ({column})::pg_catalog.point END AS __honua_wgs84_point
                  FROM {source}
            """);
        AppendConditions(sql, conditions, "WHERE");
        sql.Append(CultureInfo.InvariantCulture, $"""

                  ORDER BY {_primaryKeyColumn}
                  OFFSET 0) AS candidates
            ORDER BY candidates.{_primaryKeyColumn}
            """);
    }

    private string BuildRasterPointColumns(FeatureQuery query, string geometrySelect)
    {
        var column = $"{_geometryColumn}::geometry";
        var direct = IsOrdinaryRasterPoint(column);
        if (!CanReadNativeRasterPoints(query))
        {
            if (!CanReadMercatorGridPoints(query))
            {
                return $"{geometrySelect} AS geometry, NULL::pg_catalog.point AS __honua_wgs84_point";
            }

            // Keep the original transformed viewport predicate. Verify source ordinates
            // independently before bypassing the clamp. CASE keeps ST_X/Y off non-points.
            var latitude = DatumTransformSql.WebMercatorMaxLatitudeLiteral;
            direct = $"CASE WHEN {direct} THEN ST_X({column}) BETWEEN -180 AND 180 " +
                     $"AND ST_Y({column}) BETWEEN -{latitude} AND {latitude} END";
        }

        // Preserve the normal encoded geometry for mixed rows. Only XY points in the exact
        // viewport can bypass WKB serialization and be sent as a native pair of doubles.
        return $"CASE WHEN {direct} THEN NULL ELSE {geometrySelect} END AS geometry, " +
               $"CASE WHEN {direct} THEN ({column})::pg_catalog.point END AS __honua_wgs84_point";
    }

    private bool CanReadMercatorGridPoints(FeatureQuery query) =>
        !query.ExcludeGeometry && _geometryColumn is not null && _storageSrid == 4326 &&
        (query.OutputSrid ?? _advertisedSrid) == 3857 && query.OutputDatumTransformation is null &&
        query.SpatialFilter is
        {
            EnvelopeMinX: >= -SpatialConstants.WebMercatorExtent,
            EnvelopeMaxX: <= SpatialConstants.WebMercatorExtent,
            EnvelopeMinY: >= -SpatialConstants.WebMercatorExtent,
            EnvelopeMaxY: <= SpatialConstants.WebMercatorExtent
        } filter &&
        filter.EnvelopeMinX < filter.EnvelopeMaxX && filter.EnvelopeMinY < filter.EnvelopeMaxY &&
        IsPointEnvelope(query, filter, 3857);

    private bool CanReadGeographicPoints(FeatureQuery query, double maxLatitude) =>
        query.OutputDatumTransformation is null &&
        GeographicSridClassifier.IsGeographicSrid(_storageSrid) &&
        query.SpatialFilter is
        {
            EnvelopeMinX: >= -180,
            EnvelopeMaxX: <= 180
        } filter &&
        filter.EnvelopeMinY >= -maxLatitude && filter.EnvelopeMaxY <= maxLatitude &&
        filter.EnvelopeMinX < filter.EnvelopeMaxX && filter.EnvelopeMinY < filter.EnvelopeMaxY &&
        IsNativePointEnvelope(query, filter);
}
