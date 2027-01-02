// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure.Crs;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Infrastructure.Transforms;

internal sealed partial class PostGisCoordinateTransformService : ICoordinateTransformService
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<PostGisCoordinateTransformService> _logger;

    public PostGisCoordinateTransformService(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ILogger<PostGisCoordinateTransformService> logger)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
        double minX, double minY, double maxX, double maxY,
        int fromSrid, int toSrid,
        CancellationToken cancellationToken = default)
    {
        // Fast path: identity or Web Mercator alias
        if (IsIdentityTransform(fromSrid, toSrid))
        {
            return (minX, minY, maxX, maxY);
        }

        // Fast path: in-memory WGS84 ↔ Web Mercator
        if (TryTransformExtentInMemory(minX, minY, maxX, maxY, fromSrid, toSrid, out var result))
        {
            return result;
        }

        // Slow path: PostGIS ST_Transform
        var sampled = await TransformExtentWithPostGisAsync(minX, minY, maxX, maxY, fromSrid, toSrid, selection: null, cancellationToken)
            .ConfigureAwait(false);
        return await IncludePolesAsync(sampled, new((minX, minY, maxX, maxY), fromSrid, toSrid), cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
        double minX, double minY, double maxX, double maxY,
        int fromSrid, int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken cancellationToken = default)
    {
        // When no explicit pipeline is selected, defer to the SRID-only behavior
        // (identity / in-memory fast paths + 2-argument ST_Transform).
        if (selection?.ProjPipeline is not { Length: > 0 })
        {
            return await TransformExtentAsync(minX, minY, maxX, maxY, fromSrid, toSrid, cancellationToken)
                .ConfigureAwait(false);
        }

        // An explicit pipeline must be honored exactly, so skip the in-memory fast paths
        // (identity is still a no-op, but a selected pipeline implies a real datum shift).
        if (IsIdentityTransform(fromSrid, toSrid))
        {
            return (minX, minY, maxX, maxY);
        }

        var sampled = await TransformExtentWithPostGisAsync(minX, minY, maxX, maxY, fromSrid, toSrid, selection, cancellationToken)
            .ConfigureAwait(false);
        return await IncludePolesAsync(sampled, new((minX, minY, maxX, maxY), fromSrid, toSrid), cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<(double X, double Y)?> TransformPointAsync(
        double x, double y,
        int fromSrid, int toSrid,
        CancellationToken cancellationToken = default)
    {
        // Fast path: identity or Web Mercator alias
        if (IsIdentityTransform(fromSrid, toSrid))
        {
            return (x, y);
        }

        // Fast path: in-memory WGS84 ↔ Web Mercator
        if (TryTransformPointInMemory(x, y, fromSrid, toSrid, out var result))
        {
            return result;
        }

        // Slow path: PostGIS ST_Transform
        return await TransformPointWithPostGisAsync(x, y, fromSrid, toSrid, selection: null, cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<(double X, double Y)?> TransformPointAsync(
        double x, double y,
        int fromSrid, int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken cancellationToken = default)
    {
        // When no explicit pipeline is selected, defer to the SRID-only behavior
        // (identity / in-memory fast paths + 2-argument ST_Transform).
        if (selection?.ProjPipeline is not { Length: > 0 })
        {
            return await TransformPointAsync(x, y, fromSrid, toSrid, cancellationToken).ConfigureAwait(false);
        }

        // An explicit pipeline must be honored exactly, so skip in-memory fast paths
        // (identity is still a no-op, but a selected pipeline implies a real datum shift).
        if (IsIdentityTransform(fromSrid, toSrid))
        {
            return (x, y);
        }

        return await TransformPointWithPostGisAsync(x, y, fromSrid, toSrid, selection, cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<bool> TransformPointsAsync(
        double[] xs,
        double[] ys,
        int fromSrid,
        int toSrid,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        if (xs.Length != ys.Length)
        {
            throw new ArgumentException("Coordinate arrays must have the same length.", nameof(ys));
        }

        // Fast path: identity or Web Mercator alias — nothing to rewrite.
        if (xs.Length == 0 || IsIdentityTransform(fromSrid, toSrid))
        {
            return true;
        }

        // Fast path: in-memory WGS84 ↔ Web Mercator — CPU-only math, so run the whole
        // batch synchronously without per-point async overhead.
        if (IsWgs84Srid(fromSrid) && IsWebMercatorSrid(toSrid))
        {
            for (var index = 0; index < xs.Length; index++)
            {
                (xs[index], ys[index]) = LonLatToWebMercator(xs[index], ys[index]);
            }

            return true;
        }

        if (IsWebMercatorSrid(fromSrid) && IsWgs84Srid(toSrid))
        {
            for (var index = 0; index < xs.Length; index++)
            {
                (xs[index], ys[index]) = WebMercatorToLonLat(xs[index], ys[index]);
            }

            return true;
        }

        // Slow path: one PostGIS ST_Transform round trip for the entire batch.
        return await TransformPointsWithPostGisAsync(xs, ys, fromSrid, toSrid, selection: null, cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<bool> TransformPointsAsync(
        double[] xs,
        double[] ys,
        int fromSrid,
        int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken cancellationToken = default)
    {
        if (selection?.ProjPipeline is not { Length: > 0 })
        {
            return await TransformPointsAsync(xs, ys, fromSrid, toSrid, cancellationToken)
                .ConfigureAwait(false);
        }

        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        if (xs.Length != ys.Length)
        {
            throw new ArgumentException("Coordinate arrays must have the same length.", nameof(ys));
        }

        if (xs.Length == 0 || IsIdentityTransform(fromSrid, toSrid))
        {
            return true;
        }

        return await TransformPointsWithPostGisAsync(xs, ys, fromSrid, toSrid, selection, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool IsIdentityTransform(int fromSrid, int toSrid)
        => fromSrid == toSrid || (IsWebMercatorSrid(fromSrid) && IsWebMercatorSrid(toSrid));

    private static bool IsWebMercatorSrid(int srid)
        => Honua.Core.Features.Shared.Models.SpatialReferenceExtensions.IsWebMercatorSrid(srid);

    private static bool IsWgs84Srid(int srid)
        => srid == 4326;

    private const int ExtentSampleSegmentsPerEdge = 4;

    private static bool TryTransformExtentInMemory(
        double minX, double minY, double maxX, double maxY,
        int fromSrid, int toSrid,
        out (double MinX, double MinY, double MaxX, double MaxY) result)
    {
        if (IsWgs84Srid(fromSrid) && IsWebMercatorSrid(toSrid))
        {
            result = TransformSampledExtent(minX, minY, maxX, maxY, LonLatToWebMercator);
            return true;
        }

        if (IsWebMercatorSrid(fromSrid) && IsWgs84Srid(toSrid))
        {
            result = TransformSampledExtent(minX, minY, maxX, maxY, WebMercatorToLonLat);
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryTransformPointInMemory(
        double x, double y,
        int fromSrid, int toSrid,
        out (double X, double Y) result)
    {
        if (IsWgs84Srid(fromSrid) && IsWebMercatorSrid(toSrid))
        {
            result = LonLatToWebMercator(x, y);
            return true;
        }

        if (IsWebMercatorSrid(fromSrid) && IsWgs84Srid(toSrid))
        {
            result = WebMercatorToLonLat(x, y);
            return true;
        }

        result = default;
        return false;
    }

    private static (double X, double Y) LonLatToWebMercator(double longitude, double latitude)
        => WebMercatorMath.LonLatToWebMercator(longitude, latitude);

    private static (double Lon, double Lat) WebMercatorToLonLat(double x, double y)
        => WebMercatorMath.WebMercatorToLonLat(x, y);

    private static (double MinX, double MinY, double MaxX, double MaxY) TransformSampledExtent(
        double minX, double minY, double maxX, double maxY,
        Func<double, double, (double X, double Y)> transform)
    {
        return WebMercatorMath.TransformSampledExtent(
            minX,
            minY,
            maxX,
            maxY,
            transform,
            ExtentSampleSegmentsPerEdge);
    }

    private static (string EdgesCte, string XminSelect, string XmaxSelect) BuildExtentBoundsSql(
        bool wrapped,
        Func<string, string> transformOf)
    {
        if (!wrapped)
        {
            return (string.Empty, "MIN(ST_X(geom))", "MAX(ST_X(geom))");
        }

        var edgesCte = $$"""
            ,
            edges AS (
                SELECT {{transformOf("edge_points.min_pt")}} AS min_edge,
                       {{transformOf("edge_points.max_pt")}} AS max_edge,
                       EXISTS (
                           SELECT 1
                           FROM spatial_ref_sys
                           WHERE srid = @toSrid
                             AND proj4text LIKE '%+proj=longlat%'
                       ) AS to_is_geographic
                FROM (
                    SELECT ST_SetSRID(ST_MakePoint(@minX, @minY), @fromSrid) AS min_pt,
                           ST_SetSRID(ST_MakePoint(@maxX, @minY), @fromSrid) AS max_pt
                ) edge_points
            )
            """;
        const string xminSelect =
            "CASE WHEN (SELECT (to_is_geographic OR @toIsWebMercator) AND ST_X(min_edge) > ST_X(max_edge) FROM edges) THEN (SELECT ST_X(min_edge) FROM edges) ELSE MIN(ST_X(geom)) END";
        const string xmaxSelect =
            "CASE WHEN (SELECT (to_is_geographic OR @toIsWebMercator) AND ST_X(min_edge) > ST_X(max_edge) FROM edges) THEN (SELECT ST_X(max_edge) FROM edges) ELSE MAX(ST_X(geom)) END";
        return (edgesCte, xminSelect, xmaxSelect);
    }

    private async Task<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentWithPostGisAsync(
        double minX, double minY, double maxX, double maxY,
        int fromSrid, int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken cancellationToken)
    {
        try
        {
            Log.PostGisFallbackExtent(_logger, fromSrid, toSrid);

            // Execute selected pipelines as coordinate operations, not CRS definitions,
            // routing through DatumTransformSql so +proj=noop, projected-endpoint composition,
            // and Web Mercator latitude clamping apply consistently.
            string TransformOf(string pointExpression) =>
                DatumTransformSql.BuildTransformExpression(pointExpression, toSrid, selection, fromSrid);

            var transformExpression = TransformOf("geom");

            // A dateline-crossing geographic input (minX > maxX) must stay wrapped in the output
            // instead of collapsing the sampled X values into a single global min/max — that both
            // inflates the bbox and drops the far-side sliver. When the target CRS is geographic or
            // Web Mercator and remains wrapped (min_edge > max_edge), take the output X bounds from
            // the transformed western/eastern edges directly. For projected target CRSs (such as
            // EPSG:2193 / NZTM where the northern edge is wider than the southern edge), compute
            // MIN/MAX over every sampled point so the returned box encloses the full input extent.
            var wrapped = WebMercatorMath.IsAntimeridianCrossing(minX, maxX);
            var toIsWebMercator = IsWebMercatorSrid(toSrid);
            var halfSpan = IsWebMercatorSrid(fromSrid) ? SpatialConstants.WebMercatorExtent : 180.0;
            var fullSpan = 2.0 * halfSpan;
            var (edgesCte, xminSelect, xmaxSelect) = BuildExtentBoundsSql(wrapped, TransformOf);

            await using var connection = await _connectionProvider
                .OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $$"""
                WITH fractions AS (
                    SELECT generate_series(0, @sampleSegments)::double precision / @sampleSegments AS t
                ),
                longitude_samples AS (
                    SELECT
                        CASE
                            WHEN @maxX >= @minX THEN @minX + ((@maxX - @minX) * t)
                            ELSE
                                CASE
                                    WHEN @minX + (((@maxX + @fullSpan) - @minX) * t) > @halfSpan
                                        THEN @minX + (((@maxX + @fullSpan) - @minX) * t) - @fullSpan
                                    ELSE @minX + (((@maxX + @fullSpan) - @minX) * t)
                                END
                        END AS x,
                        t
                    FROM fractions
                ),
                points AS (
                    SELECT ST_SetSRID(ST_MakePoint(x, @minY), @fromSrid) AS geom
                    FROM longitude_samples
                    UNION
                    SELECT ST_SetSRID(ST_MakePoint(x, @maxY), @fromSrid) AS geom
                    FROM longitude_samples
                    UNION
                    SELECT ST_SetSRID(ST_MakePoint(@minX, @minY + ((@maxY - @minY) * t)), @fromSrid) AS geom
                    FROM fractions
                    UNION
                    SELECT ST_SetSRID(ST_MakePoint(@maxX, @minY + ((@maxY - @minY) * t)), @fromSrid) AS geom
                    FROM fractions
                    UNION
                    SELECT ST_SetSRID(
                        ST_MakePoint(
                            CASE
                                WHEN @maxX >= @minX THEN (@minX + @maxX) / 2.0
                                ELSE
                                    CASE
                                        WHEN @minX + (((@maxX + @fullSpan) - @minX) * 0.5) > @halfSpan
                                            THEN @minX + (((@maxX + @fullSpan) - @minX) * 0.5) - @fullSpan
                                        ELSE @minX + (((@maxX + @fullSpan) - @minX) * 0.5)
                                    END
                            END,
                            (@minY + @maxY) / 2.0
                        ),
                        @fromSrid) AS geom
                ),
                -- Reuse the projected point across all four bounds.
                transformed AS MATERIALIZED (
                    SELECT {{transformExpression}} AS geom
                    FROM points
                ){{edgesCte}}
                SELECT {{xminSelect}} AS xmin,
                       MIN(ST_Y(geom)) AS ymin,
                       {{xmaxSelect}} AS xmax,
                       MAX(ST_Y(geom)) AS ymax
                FROM transformed
                """;

            AddParameter(command, "@minX", minX);
            AddParameter(command, "@minY", minY);
            AddParameter(command, "@maxX", maxX);
            AddParameter(command, "@maxY", maxY);
            AddParameter(command, "@fromSrid", fromSrid);
            AddParameter(command, "@toSrid", toSrid);
            AddParameter(command, "@sampleSegments", ExtentSampleSegmentsPerEdge);
            AddParameter(command, "@halfSpan", halfSpan);
            AddParameter(command, "@fullSpan", fullSpan);
            AddParameter(command, "@toIsWebMercator", toIsWebMercator);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return ReadFiniteExtent(reader);
        }
        catch (Exception ex) when (ex is OperationCanceledException || PostgresCrsRegistry.IsTransientConnectionError(ex))
        {
            throw;
        }
        // Intentionally generic: this is the last-resort PostGIS ST_Transform fallback path;
        // on failure there is nowhere further to fall back to, so log and return null for the
        // caller to treat as "transform unavailable".
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.PostGisTransformFailed(_logger, fromSrid, toSrid, ex);
            return null;
        }
    }

    private async Task<(double X, double Y)?> TransformPointWithPostGisAsync(
        double x, double y,
        int fromSrid, int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken cancellationToken)
    {
        try
        {
            Log.PostGisFallbackPoint(_logger, fromSrid, toSrid);

            await using var connection = await _connectionProvider
                .OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = connection.CreateCommand();

            // Execute selected pipelines as coordinate operations, not CRS definitions,
            // routing through DatumTransformSql so +proj=noop, projected-endpoint composition,
            // and Web Mercator latitude clamping apply consistently.
            command.CommandText = $"""
                SELECT ST_X(geom) AS x, ST_Y(geom) AS y
                FROM (
                    SELECT {DatumTransformSql.BuildTransformExpression("p.src", toSrid, selection, fromSrid)} AS geom
                    FROM (
                        SELECT ST_SetSRID(ST_MakePoint(@x, @y), @fromSrid) AS src
                    ) p
                ) t
                """;

            AddParameter(command, "@x", x);
            AddParameter(command, "@y", y);
            AddParameter(command, "@fromSrid", fromSrid);
            AddParameter(command, "@toSrid", toSrid);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return ReadFinitePoint(reader);
        }
        catch (Exception ex) when (ex is OperationCanceledException || PostgresCrsRegistry.IsTransientConnectionError(ex))
        {
            throw;
        }
        // Intentionally generic: this is the last-resort PostGIS ST_Transform fallback path;
        // on failure there is nowhere further to fall back to, so log and return null for the
        // caller to treat as "transform unavailable".
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.PostGisTransformFailed(_logger, fromSrid, toSrid, ex);
            return null;
        }
    }

    private async Task<bool> TransformPointsWithPostGisAsync(
        double[] xs,
        double[] ys,
        int fromSrid,
        int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken cancellationToken)
    {
        try
        {
            Log.PostGisFallbackPoints(_logger, xs.Length, fromSrid, toSrid);

            await using var connection = await _connectionProvider
                .OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT ST_X(t.geom) AS x, ST_Y(t.geom) AS y
                FROM (
                    SELECT {DatumTransformSql.BuildTransformExpression("p.src", toSrid, selection, fromSrid)} AS geom,
                           p.ord
                    FROM (
                        SELECT ST_SetSRID(ST_MakePoint(u.x, u.y), @fromSrid) AS src,
                               u.ord
                        FROM unnest(@xs, @ys) WITH ORDINALITY AS u(x, y, ord)
                    ) p
                    -- Prevent flattening so X and Y share one projection per pair.
                    OFFSET 0
                ) t
                ORDER BY t.ord
                """;

            AddParameter(command, "@xs", xs);
            AddParameter(command, "@ys", ys);
            AddParameter(command, "@fromSrid", fromSrid);
            AddParameter(command, "@toSrid", toSrid);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var index = 0;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (index >= xs.Length || ReadFinitePoint(reader) is not { } point)
                {
                    return false;
                }

                // Equal-area projections return NaN outside the globe outline without raising a SQL error.
                xs[index] = point.X;
                ys[index] = point.Y;
                index++;
            }

            return index == xs.Length;
        }
        catch (Exception ex) when (ex is OperationCanceledException || PostgresCrsRegistry.IsTransientConnectionError(ex))
        {
            throw;
        }
        // Intentionally generic: this is the last-resort PostGIS ST_Transform fallback path;
        // on failure there is nowhere further to fall back to, so log and return false for the
        // caller to treat as "transform unavailable".
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.PostGisTransformFailed(_logger, fromSrid, toSrid, ex);
            return false;
        }
    }

    private static (double MinX, double MinY, double MaxX, double MaxY)? ReadFiniteExtent(
        System.Data.Common.DbDataReader reader)
    {
        if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3))
        {
            return null;
        }

        var minX = reader.GetDouble(0);
        var minY = reader.GetDouble(1);
        var maxX = reader.GetDouble(2);
        var maxY = reader.GetDouble(3);
        return double.IsFinite(minX) && double.IsFinite(minY) &&
               double.IsFinite(maxX) && double.IsFinite(maxY)
            ? (minX, minY, maxX, maxY)
            : null;
    }

    private static (double X, double Y)? ReadFinitePoint(System.Data.Common.DbDataReader reader)
    {
        if (reader.IsDBNull(0) || reader.IsDBNull(1))
        {
            return null;
        }

        var x = reader.GetDouble(0);
        var y = reader.GetDouble(1);
        return double.IsFinite(x) && double.IsFinite(y) ? (x, y) : null;
    }

    private static void AddParameter(System.Data.Common.DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 7300,
            Level = LogLevel.Debug,
            Message = "Falling back to PostGIS ST_Transform for extent: SRID {FromSrid} → {ToSrid}")]
        public static partial void PostGisFallbackExtent(ILogger logger, int fromSrid, int toSrid);

        [LoggerMessage(
            EventId = 7301,
            Level = LogLevel.Debug,
            Message = "Falling back to PostGIS ST_Transform for point: SRID {FromSrid} → {ToSrid}")]
        public static partial void PostGisFallbackPoint(ILogger logger, int fromSrid, int toSrid);

        [LoggerMessage(
            EventId = 7302,
            Level = LogLevel.Warning,
            Message = "PostGIS coordinate transform failed from SRID {FromSrid} to {ToSrid}")]
        public static partial void PostGisTransformFailed(ILogger logger, int fromSrid, int toSrid, Exception exception);

        [LoggerMessage(
            EventId = 7303,
            Level = LogLevel.Debug,
            Message = "Falling back to PostGIS ST_Transform for {PointCount} points: SRID {FromSrid} → {ToSrid}")]
        public static partial void PostGisFallbackPoints(ILogger logger, int pointCount, int fromSrid, int toSrid);
    }
}
