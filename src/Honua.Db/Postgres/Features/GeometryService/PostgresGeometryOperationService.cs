// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Data.Common;
using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Db.Postgres.Features.GeometryService;

internal sealed class PostgresGeometryOperationService(
    IAdoNetDatabaseConnectionProvider connectionProvider) : IGeometryOperationService
{
    internal const string WktUnitFallbackRegex =
        @"UNIT\[[^,\]]+,\s*([0-9.eE+-]+)(?:,\s*AUTHORITY\[[^\]]*\])?\](?:\s*,\s*(?:AXIS|AUTHORITY)\[[^\]]*\])*\s*\]$";

    internal const string CrsMetricsSql = $"""
        SELECT
            CASE
                WHEN COALESCE(proj4text, '') ILIKE '%+proj=geocent%'
                    OR upper(ltrim(COALESCE(srtext, ''))) LIKE 'GEOCCS[%'
                    OR (
                        upper(ltrim(COALESCE(srtext, ''))) LIKE 'GEODCRS[%'
                        AND upper(COALESCE(srtext, '')) LIKE '%CS[CARTESIAN%'
                    )
                THEN FALSE
                WHEN upper(ltrim(COALESCE(srtext, ''))) LIKE 'GEOGCS[%'
                    OR upper(ltrim(COALESCE(srtext, ''))) LIKE 'GEOGRAPHICCRS[%'
                    OR upper(ltrim(COALESCE(srtext, ''))) LIKE 'GEOGCRS[%'
                    OR COALESCE(proj4text, '') ILIKE '%+proj=longlat%'
                    OR COALESCE(proj4text, '') ILIKE '%+proj=latlong%'
                    OR COALESCE(proj4text, '') ILIKE '%+proj=latlon%'
                    OR (
                        upper(ltrim(COALESCE(srtext, ''))) LIKE 'GEODCRS[%'
                        AND (
                            upper(COALESCE(srtext, '')) LIKE '%CS[ELLIPSOIDAL%'
                            OR upper(COALESCE(srtext, '')) LIKE '%AXIS["LATITUDE"%'
                            OR upper(COALESCE(srtext, '')) LIKE '%AXIS["LONGITUDE"%'
                        )
                    )
                THEN TRUE
                ELSE FALSE
            END AS is_geographic,
            COALESCE(
                NULLIF((regexp_match(COALESCE(proj4text, ''), '[+]to_meter=([0-9.eE+-]+)'))[1], '')::double precision,
                CASE
                    WHEN COALESCE(proj4text, '') ~ '\+units=m(\s|$)' THEN 1.0
                    WHEN COALESCE(proj4text, '') ILIKE '%+units=km%' THEN 1000.0
                    WHEN COALESCE(proj4text, '') ILIKE '%+units=us-ft%' THEN 0.3048006096012192
                    WHEN COALESCE(proj4text, '') ILIKE '%+units=ft%' THEN 0.3048
                    WHEN COALESCE(proj4text, '') ILIKE '%+units=mi%' THEN 1609.344
                    WHEN COALESCE(proj4text, '') ILIKE '%+units=yd%' THEN 0.9144
                    WHEN COALESCE(proj4text, '') ILIKE '%+units=nm%' THEN 1852.0
                    ELSE NULL
                END,
                NULLIF((regexp_match(COALESCE(srtext, ''), '{WktUnitFallbackRegex}'))[1], '')::double precision,
                1.0
            ) AS meters_per_unit
        FROM spatial_ref_sys
        WHERE srid = $1
        LIMIT 1
        """;

    // A class rather than a struct so numeric CRS factors do not cross async chains as structs on Native AOT.
    private sealed record CrsMetrics(bool IsGeographic, double MetersPerUnit)
    {
        public bool IsWebMercator { get; init; }

        // Web Mercator metres stretch by sec(latitude) on the ground, so its distances and areas are measured on the spheroid.
        public bool MeasuresOnSpheroid => IsGeographic || IsWebMercator;
    }
    private static readonly ConcurrentDictionary<int, CrsMetrics> _crsMetricsCache = new();

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider = connectionProvider
        ?? throw new ArgumentNullException(nameof(connectionProvider));

    // Web Mercator (EPSG:3857) is only well-defined within roughly ±85.0511° latitude.
    // Projecting into it clamps latitudes to this band. Geographic buffers do not use
    // Web Mercator; they buffer on the spheroid and transform back to the input SRID.
    private const double WebMercatorMaxAbsoluteLatitudeDegrees = 85.0511287798066;

    public async Task<byte[]> BufferAsync(byte[] wkb, int srid, double distance, bool geodesic, CancellationToken ct = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        var crsMetrics = await GetCrsMetricsAsync(connection, srid, ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        // Transform to WGS84 before geography cast; PostGIS geography only supports SRID 4326.
        // Wrap result with ST_SetSRID to ensure the output geometry has SRID 4326 set explicitly.
        var (geometryExpression, commandDistance) = geodesic
            ? ("ST_SetSRID(ST_Buffer(ST_Transform(ST_SetSRID($1::geometry, $2), 4326)::geography, $3)::geometry, 4326)", distance)
            : ResolvePlanarBufferCommand(crsMetrics, distance);
        cmd.CommandText = WrapBufferSql(geometryExpression);
        cmd.Parameters.Add(new NpgsqlParameter { Value = wkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });
        cmd.Parameters.Add(new NpgsqlParameter { Value = commandDistance });

        try
        {
            var (wkbResult, hasNonFinite) = await ExecuteBufferQueryAsync(cmd, ct).ConfigureAwait(false);
            if (hasNonFinite)
            {
                throw new ArgumentException("Buffer distance places the geometry outside the projection domain.", nameof(distance));
            }

            return wkbResult;
        }
        catch (PostgresException ex) when (IsProjectionDomainError(ex))
        {
            throw new ArgumentException("Buffer distance places the geometry outside the projection domain.", nameof(distance), ex);
        }
    }

    public async Task<BufferPlane> ProjectToBufferPlaneAsync(byte[] wkb, int srid, CancellationToken ct = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        var crsMetrics = await GetCrsMetricsAsync(connection, srid, ct).ConfigureAwait(false);
        if (!crsMetrics.MeasuresOnSpheroid)
        {
            return new BufferPlane(wkb, crsMetrics.MetersPerUnit);
        }

        // ST_Buffer(geography) buffers in the plane _ST_BestSRID picks, with the distance in that plane's meters.
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "WITH input AS (SELECT ST_Transform(ST_SetSRID($1::geometry, $2), 4326)::geography AS g) " +
            "SELECT ST_AsBinary(ST_Transform(g::geometry, _ST_BestSRID(g))) FROM input";
        cmd.Parameters.Add(new NpgsqlParameter { Value = wkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });

        try
        {
            var projected = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as byte[]
                ?? throw new InvalidOperationException("PostGIS buffer projection returned null.");
            return new BufferPlane(projected, MetersPerUnit: 1.0);
        }
        catch (PostgresException ex) when (IsProjectionDomainError(ex))
        {
            throw new ArgumentException("The geometry lies outside the projection domain.", nameof(wkb), ex);
        }
    }

    private static string WrapBufferSql(string geometryExpression)
        // PostGIS 3.6 rejects out-of-domain spheroid buffer distances with XX000, whereas
        // PostGIS 3.4 silently returns NaN coordinates (for example for distance 1e308).
        // Inspect coordinates in PostGIS because NTS WKBReader rejects NaN polygon rings as unclosed.
        => $"WITH buffered AS (SELECT {geometryExpression} AS g) " +
           "SELECT ST_AsBinary(g), EXISTS (" +
           "SELECT 1 FROM ST_DumpPoints(g) AS dp " +
           "WHERE NOT (ST_X(dp.geom) > '-Infinity'::float8 AND ST_X(dp.geom) < 'Infinity'::float8 " +
           "AND ST_Y(dp.geom) > '-Infinity'::float8 AND ST_Y(dp.geom) < 'Infinity'::float8)) " +
           "FROM buffered";

    private static async Task<(byte[] Wkb, bool HasNonFinite)> ExecuteBufferQueryAsync(DbCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || await reader.IsDBNullAsync(0, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("PostGIS buffer returned null.");
        }

        var hasNonFinite = reader.GetBoolean(1);
        var wkb = hasNonFinite ? [] : await reader.GetFieldValueAsync<byte[]>(0, ct).ConfigureAwait(false);
        return (wkb, hasNonFinite);
    }

    private static (string GeometryExpression, double Distance) ResolvePlanarBufferCommand(CrsMetrics crsMetrics, double distance)
    {
        if (crsMetrics.MeasuresOnSpheroid)
        {
            // The distance is already ground meters. Buffer on the spheroid and transform
            // back to the input SRID. A single Web Mercator scale factor is wrong
            // across a tall geometry and near the poles.
            return (
                "ST_Transform(ST_Buffer(ST_Transform(ST_SetSRID($1::geometry, $2), 4326)::geography, $3)::geometry, $2)",
                distance);
        }

        return (
            "ST_Buffer(ST_SetSRID($1::geometry, $2), $3)",
            ConvertMetersToNativeUnits(distance, crsMetrics.MetersPerUnit));
    }

    private static bool IsProjectionDomainError(PostgresException exception)
        => exception.SqlState == PostgresErrorCodes.InternalError &&
           exception.MessageText.Contains("projection domain", StringComparison.OrdinalIgnoreCase);

    public async Task<byte[]> SimplifyAsync(byte[] wkb, double tolerance, bool preserveTopology, CancellationToken ct = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        cmd.CommandText = preserveTopology
            ? "SELECT ST_AsBinary(ST_SimplifyPreserveTopology($1::geometry, $2))"
            : "SELECT ST_AsBinary(ST_Simplify($1::geometry, $2))";

        cmd.Parameters.Add(new NpgsqlParameter { Value = wkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = tolerance });

        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result as byte[] ?? throw new InvalidOperationException("PostGIS simplify returned null.");
    }

    public async Task<byte[]> ProjectAsync(byte[] wkb, int fromSrid, int toSrid, CancellationToken ct = default)
        => (await ProjectManyAsync([wkb], new ProjectionSrids(fromSrid, toSrid), ct).ConfigureAwait(false))[0];

    public async Task<IReadOnlyList<byte[]>> ProjectManyAsync(
        IReadOnlyList<byte[]> wkbs,
        ProjectionSrids srids,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wkbs);

        // Same-SRID no-op optimization
        if (srids.Source == srids.Target || wkbs.Count == 0)
        {
            return wkbs;
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SelectPerItem("ST_AsBinary(ST_Transform(ST_SetSRID(item.wkb::geometry, $2), $3))");
        cmd.Parameters.Add(new NpgsqlParameter
        {
            Value = wkbs.Select(wkb => ClampSourceForWebMercator(wkb, srids.Source, srids.Target)).ToArray()
        });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srids.Source });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srids.Target });

        return await ReadPerItemAsync<byte[]>(cmd, "project", ct).ConfigureAwait(false);
    }

    private static string SelectPerItem(string expression)
        => $"SELECT {expression} FROM unnest($1::bytea[]) WITH ORDINALITY AS item(wkb, position) ORDER BY item.position";

    private static async Task<IReadOnlyList<T>> ReadPerItemAsync<T>(DbCommand cmd, string operation, CancellationToken ct)
    {
        var results = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (await reader.IsDBNullAsync(0, ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"PostGIS {operation} returned null.");
            }

            results.Add(await reader.GetFieldValueAsync<T>(0, ct).ConfigureAwait(false));
        }

        return results;
    }

    public async Task<byte[]> ProjectAsync(
        byte[] wkb,
        int fromSrid,
        int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken ct = default)
    {
        // No explicit pipeline selected: defer to the SRID-only path (PROJ default pipeline
        // plus the Web Mercator latitude clamp).
        if (selection?.ProjPipeline is not { Length: > 0 })
        {
            return await ProjectAsync(wkb, fromSrid, toSrid, ct).ConfigureAwait(false);
        }

        // Same-SRID no-op optimization (a selected pipeline implies a real datum shift,
        // but identity stays a no-op).
        if (fromSrid == toSrid)
        {
            return wkb;
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        wkb = ClampSourceForWebMercator(wkb, fromSrid, toSrid);

        // Honor the explicit (GSR-parity) datum-transformation pipeline through the shared
        // chokepoint that emits ST_TransformPipeline. The pipeline string is
        // catalog-sourced (never user input), so it is embedded as a literal exactly as the
        // feature-query builders do.
        cmd.CommandText = $"SELECT ST_AsBinary({DatumTransformSql.BuildTransformExpression("ST_SetSRID($1::geometry, $2)", toSrid, selection, fromSrid)})";

        cmd.Parameters.Add(new NpgsqlParameter { Value = wkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = fromSrid });

        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result as byte[] ?? throw new InvalidOperationException("PostGIS project returned null.");
    }

    private static bool IsWebMercatorSrid(int srid)
        => SpatialReferenceExtensions.IsWebMercatorSrid(srid);

    internal static byte[] ClampSourceForWebMercator(byte[] wkb, int fromSrid, int toSrid)
    {
        if (!GeographicSridClassifier.IsGeographicSrid(fromSrid) || !IsWebMercatorSrid(toSrid))
        {
            return wkb;
        }

        return ClampWebMercatorLatitudes(wkb, fromSrid);
    }

    private static byte[] ClampWebMercatorLatitudes(byte[] wkb, int srid)
    {
        var geometry = new WKBReader().Read(wkb);
        var filter = new WebMercatorLatitudeClampFilter();
        geometry.Apply(filter);
        if (!filter.GeometryChanged)
        {
            return wkb;
        }

        geometry.SRID = srid;
        var coordinates = geometry.Coordinates;
        var emitZ = coordinates.Any(static coordinate => !double.IsNaN(coordinate.Z));
        var emitM = coordinates.Any(static coordinate => !double.IsNaN(coordinate.M));
        return new GeometryWkbWriter { WritesZ = emitZ, WritesM = emitM }.Write(geometry);
    }

    private sealed class WebMercatorLatitudeClampFilter : ICoordinateSequenceFilter
    {
        public bool Done => false;

        public bool GeometryChanged { get; private set; }

        public void Filter(CoordinateSequence seq, int i)
        {
            var latitude = seq.GetY(i);
            var clamped = Math.Clamp(
                latitude,
                -WebMercatorMaxAbsoluteLatitudeDegrees,
                WebMercatorMaxAbsoluteLatitudeDegrees);
            if (clamped.Equals(latitude))
            {
                return;
            }

            seq.SetOrdinate(i, Ordinate.Y, clamped);
            GeometryChanged = true;
        }
    }

    public async Task<byte[]> MakeValidAsync(byte[] wkb, int srid, CancellationToken ct = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        cmd.CommandText = "SELECT ST_AsBinary(ST_MakeValid(ST_SetSRID($1::geometry, $2)))";

        cmd.Parameters.Add(new NpgsqlParameter { Value = wkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });

        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result as byte[] ?? throw new InvalidOperationException("PostGIS MakeValid returned null.");
    }

    public async Task<byte[]> UnionAsync(byte[][] wkbs, int srid, CancellationToken ct = default)
    {
        if (wkbs.Length == 0)
        {
            throw new ArgumentException("At least one geometry is required for union.", nameof(wkbs));
        }

        if (wkbs.Length == 1)
        {
            return wkbs[0];
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        // Build a UNION of all geometries using ST_Union aggregate over unnested array
        cmd.CommandText = "SELECT ST_AsBinary(ST_Union(ST_SetSRID(geom::geometry, $2))) FROM unnest($1::bytea[]) AS geom";

        cmd.Parameters.Add(new NpgsqlParameter { Value = wkbs });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });

        var result = await ExecuteOverlayAsync(cmd, wkbs, ct).ConfigureAwait(false);
        return result as byte[] ?? throw new InvalidOperationException("PostGIS union returned null.");
    }

    public async Task<byte[]> IntersectAsync(byte[] targetWkb, byte[] intersectorWkb, int srid, CancellationToken ct = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        cmd.CommandText = """
            SELECT ST_AsBinary(
                COALESCE(
                    ST_Intersection(ST_SetSRID($1::geometry, $3), ST_SetSRID($2::geometry, $3)),
                    ST_GeomFromText('GEOMETRYCOLLECTION EMPTY', $3)
                ))
            """;

        cmd.Parameters.Add(new NpgsqlParameter { Value = targetWkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = intersectorWkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });

        var result = await ExecuteOverlayAsync(cmd, [targetWkb, intersectorWkb], ct).ConfigureAwait(false);
        return result as byte[] ?? throw new InvalidOperationException("PostGIS intersect returned null.");
    }

    public async Task<byte[]> ClipAsync(byte[] targetWkb, byte[] clipEnvelopeWkb, int srid, CancellationToken ct = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        cmd.CommandText = """
            SELECT ST_AsBinary(
                COALESCE(
                    ST_Intersection(ST_SetSRID($1::geometry, $3), ST_Envelope(ST_SetSRID($2::geometry, $3))),
                    ST_GeomFromText('GEOMETRYCOLLECTION EMPTY', $3)
                ))
            """;

        cmd.Parameters.Add(new NpgsqlParameter { Value = targetWkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = clipEnvelopeWkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });

        var result = await ExecuteOverlayAsync(cmd, [targetWkb, clipEnvelopeWkb], ct).ConfigureAwait(false);
        return result as byte[] ?? throw new InvalidOperationException("PostGIS clip returned null.");
    }

    public async Task<byte[]> DifferenceAsync(byte[] targetWkb, byte[] eraserWkb, int srid, CancellationToken ct = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        cmd.CommandText = """
            SELECT ST_AsBinary(
                COALESCE(
                    ST_Difference(ST_SetSRID($1::geometry, $3), ST_SetSRID($2::geometry, $3)),
                    ST_GeomFromText('GEOMETRYCOLLECTION EMPTY', $3)
                ))
            """;

        cmd.Parameters.Add(new NpgsqlParameter { Value = targetWkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = eraserWkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });

        var result = await ExecuteOverlayAsync(cmd, [targetWkb, eraserWkb], ct).ConfigureAwait(false);
        return result as byte[] ?? throw new InvalidOperationException("PostGIS difference returned null.");
    }

    // GEOS cannot overlay an input that crosses itself, such as a bow-tie ring. That is a problem
    // with the request, so it is reported as invalid input rather than as a server error.
    private static async Task<object?> ExecuteOverlayAsync(DbCommand command, IReadOnlyList<byte[]> inputs, CancellationToken ct)
    {
        try
        {
            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InternalError
            && exception.MessageText.Contains("TopologyException", StringComparison.Ordinal)
            && inputs.Any(wkb => !new WKBReader().Read(wkb).IsValid))
        {
            throw new ArgumentException(
                "An input geometry is not valid for this operation: a ring crosses itself or another ring. "
                + "Repair or simplify it first.",
                exception);
        }
    }

    public async Task<double> AreaAsync(byte[] wkb, int srid, CancellationToken ct = default)
        => (await AreaManyAsync([wkb], srid, ct).ConfigureAwait(false))[0];

    public Task<IReadOnlyList<double>> AreaManyAsync(IReadOnlyList<byte[]> wkbs, int srid, CancellationToken ct = default)
        => MeasurePerItemAsync(new PerItemMeasurement(_areaMeasure, wkbs, srid), ct);

    public async Task<double> LengthAsync(byte[] wkb, int srid, CancellationToken ct = default)
        => (await LengthManyAsync([wkb], srid, ct).ConfigureAwait(false))[0];

    public Task<IReadOnlyList<double>> LengthManyAsync(IReadOnlyList<byte[]> wkbs, int srid, CancellationToken ct = default)
        => MeasurePerItemAsync(new PerItemMeasurement(_lengthMeasure, wkbs, srid), ct);

    private sealed record Measure(string Name, string SqlFunction, Func<double, double> UnitFactor);

    private sealed record PerItemMeasurement(Measure Measure, IReadOnlyList<byte[]> Wkbs, int Srid);

    private static readonly Measure _areaMeasure = new(
        "area", "ST_Area", static metersPerUnit => metersPerUnit * metersPerUnit);
    private static readonly Measure _lengthMeasure = new(
        "length", "ST_Length", static metersPerUnit => metersPerUnit);

    private async Task<IReadOnlyList<double>> MeasurePerItemAsync(PerItemMeasurement measurement, CancellationToken ct)
    {
        var (measure, wkbs, srid) = measurement;
        ArgumentNullException.ThrowIfNull(wkbs);
        if (wkbs.Count == 0)
        {
            return [];
        }

        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        var crsMetrics = await GetCrsMetricsAsync(connection, srid, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Parameters.Add(new NpgsqlParameter { Value = wkbs.ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });
        if (crsMetrics.MeasuresOnSpheroid)
        {
            cmd.CommandText = SelectPerItem(
                $"{measure.SqlFunction}(ST_Transform(ST_SetSRID(item.wkb::geometry, $2), 4326)::geography)");
        }
        else
        {
            cmd.CommandText = SelectPerItem($"{measure.SqlFunction}(ST_SetSRID(item.wkb::geometry, $2)) * $3");
            cmd.Parameters.Add(new NpgsqlParameter { Value = measure.UnitFactor(crsMetrics.MetersPerUnit) });
        }

        return await ReadPerItemAsync<double>(cmd, measure.Name, ct).ConfigureAwait(false);
    }

    public async Task<double> DistanceAsync(byte[] wkbA, byte[] wkbB, int srid, CancellationToken ct = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ST_Distance(
                ST_Transform(ST_SetSRID($1::geometry, $3), 4326)::geography,
                ST_Transform(ST_SetSRID($2::geometry, $3), 4326)::geography)
            """;
        cmd.Parameters.Add(new NpgsqlParameter { Value = wkbA });
        cmd.Parameters.Add(new NpgsqlParameter { Value = wkbB });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToDouble(
            result ?? throw new InvalidOperationException("PostGIS distance returned null."),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<byte[]> SegmentizeGeodesicAsync(
        byte[] wkb,
        int srid,
        double maxSegmentLengthMeters,
        CancellationToken ct = default)
    {
        ValidateMaxSegmentLength(maxSegmentLengthMeters);
        await using var connection = await _connectionProvider.OpenConnectionAsync(ct).ConfigureAwait(false);

        // Installed per call because pooled connections discard pg_temp. The bodies use
        // named arguments only: this command is parameterless, and the follow-up query's
        // $1/$2/$3 must not be rewritten into the function text.
        await using (var define = connection.CreateCommand())
        {
            define.CommandText = GeodesicSegmentizeFunctionsSql;
            await define.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var cmd = connection.CreateCommand();
        // ST_Segmentize(geography) binary-subdivides until every piece is at most the
        // limit, so a 557 km edge requested at 1 km comes back as 1024 pieces of ~544 m.
        // Split each edge into ceil(length / max) equal spheroidal steps instead.
        // Original vertices are kept; only intermediate points come from ST_Project.
        cmd.CommandText = """
            SELECT ST_AsBinary(ST_Transform(
                pg_temp.honua_geodesic_segmentize(
                    ST_Transform(ST_SetSRID($1::geometry, $2), 4326),
                    $3),
                $2))
            """;
        cmd.Parameters.Add(new NpgsqlParameter { Value = wkb });
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });
        cmd.Parameters.Add(new NpgsqlParameter { Value = maxSegmentLengthMeters });
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result as byte[] ?? throw new InvalidOperationException("PostGIS segmentize returned null.");
    }

    internal static void ValidateMaxSegmentLength(double maxSegmentLengthMeters)
    {
        if (!double.IsFinite(maxSegmentLengthMeters) || maxSegmentLengthMeters <= 0d)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxSegmentLengthMeters),
                maxSegmentLengthMeters,
                "Maximum geodesic segment length must be a finite positive number.");
        }
    }

    private const string GeodesicSegmentizeFunctionsSql = """
        CREATE OR REPLACE FUNCTION pg_temp.honua_geodesic_line(line geometry, max_m double precision)
        RETURNS geometry
        LANGUAGE sql
        STABLE
        AS $fn$
            SELECT CASE
                WHEN line IS NULL OR ST_IsEmpty(line) THEN line
                ELSE (
                    WITH segs AS (
                        SELECT row_number() OVER () AS seg_id, s.geom AS seg
                        FROM ST_DumpSegments(line) AS s
                    ),
                    calc AS (
                        SELECT
                            seg_id,
                            seg,
                            ST_Length(seg::geography) AS len,
                            LEAST(1000000.0, GREATEST(1.0, CEIL(COALESCE(ST_Length(seg::geography), 0.0) / max_m)))::int AS n,
                            ST_Azimuth(ST_StartPoint(seg)::geography, ST_EndPoint(seg)::geography) AS az
                        FROM segs
                    ),
                    pts AS (
                        SELECT
                            c.seg_id,
                            gs.i,
                            CASE
                                WHEN gs.i = 0 THEN ST_StartPoint(c.seg)
                                WHEN gs.i = c.n THEN ST_EndPoint(c.seg)
                                ELSE ST_SetSRID(
                                    ST_Project(
                                        ST_StartPoint(c.seg)::geography,
                                        gs.i * c.len / c.n,
                                        c.az)::geometry,
                                    4326)
                            END AS pt
                        FROM calc AS c
                        CROSS JOIN LATERAL generate_series(0, c.n) AS gs(i)
                    )
                    SELECT ST_SetSRID(
                        ST_RemoveRepeatedPoints(ST_MakeLine(pt ORDER BY seg_id, i)),
                        4326)
                    FROM pts
                )
            END;
        $fn$;

        CREATE OR REPLACE FUNCTION pg_temp.honua_geodesic_polygon(poly geometry, max_m double precision)
        RETURNS geometry
        LANGUAGE sql
        STABLE
        AS $fn$
            SELECT CASE
                WHEN poly IS NULL OR ST_IsEmpty(poly) THEN poly
                WHEN ST_NumInteriorRings(poly) = 0 THEN
                    ST_MakePolygon(pg_temp.honua_geodesic_line(ST_ExteriorRing(poly), max_m))
                ELSE
                    ST_MakePolygon(
                        pg_temp.honua_geodesic_line(ST_ExteriorRing(poly), max_m),
                        ARRAY(
                            SELECT pg_temp.honua_geodesic_line(ST_InteriorRingN(poly, i), max_m)
                            FROM generate_series(1, ST_NumInteriorRings(poly)) AS i
                        ))
            END;
        $fn$;

        CREATE OR REPLACE FUNCTION pg_temp.honua_geodesic_segmentize(g geometry, max_m double precision)
        RETURNS geometry
        LANGUAGE sql
        STABLE
        AS $fn$
            SELECT CASE
                WHEN g IS NULL OR ST_IsEmpty(g) THEN g
                ELSE CASE ST_GeometryType(g)
                    WHEN 'ST_LineString' THEN pg_temp.honua_geodesic_line(g, max_m)
                    WHEN 'ST_MultiLineString' THEN ST_SetSRID(ST_Collect(ARRAY(
                        SELECT pg_temp.honua_geodesic_line(d.geom, max_m)
                        FROM ST_Dump(g) AS d
                        ORDER BY d.path
                    )), 4326)
                    WHEN 'ST_Polygon' THEN pg_temp.honua_geodesic_polygon(g, max_m)
                    WHEN 'ST_MultiPolygon' THEN ST_SetSRID(ST_Collect(ARRAY(
                        SELECT pg_temp.honua_geodesic_polygon(d.geom, max_m)
                        FROM ST_Dump(g) AS d
                        ORDER BY d.path
                    )), 4326)
                    ELSE g
                END
            END;
        $fn$;
        """;

    private static double ConvertMetersToNativeUnits(double distanceMeters, double metersPerUnit)
    {
        var normalizedMetersPerUnit = NormalizeMetersPerUnit(metersPerUnit);
        return distanceMeters / normalizedMetersPerUnit;
    }

    private static double NormalizeMetersPerUnit(double metersPerUnit)
    {
        return double.IsFinite(metersPerUnit) && metersPerUnit > 0
            ? metersPerUnit
            : 1.0;
    }

    private static async Task<CrsMetrics> GetCrsMetricsAsync(DbConnection connection, int srid, CancellationToken ct)
    {
        if (IsWebMercatorSrid(srid))
        {
            return new CrsMetrics(IsGeographic: false, MetersPerUnit: 1.0) { IsWebMercator = true };
        }

        if (_crsMetricsCache.TryGetValue(srid, out var cached))
        {
            return cached;
        }

        await using var cmd = connection.CreateCommand();
        // Geographic CRS detection must be authoritative (WKT prefix or +proj=longlat).
        // WKT2 uses GEODCRS for both ellipsoidal geographic CRS and Cartesian geocentric
        // CRS (EPSG:4978). A bare GEODCRS prefix treats ECEF coordinates as latitude and
        // sends them through the geography measurement branch. Geocentric detection
        // mirrors SpatialReference.IsGeocentricByWkt: GEOCCS, +proj=geocent, and
        // GEODCRS whose CS is Cartesian are not geographic. Ellipsoidal GEODCRS stays
        // geographic.
        cmd.CommandText = CrsMetricsSql;
        cmd.Parameters.Add(new NpgsqlParameter { Value = srid });

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            // Do NOT cache the not-found fallback: an SRID registered in spatial_ref_sys
            // after server start would otherwise be pinned to the heuristic forever.
            return new CrsMetrics(IsLikelyGeographicSrid(srid), 1.0);
        }

        var isGeographic = !reader.IsDBNull(0) && reader.GetBoolean(0);
        var metersPerUnit = reader.IsDBNull(1) ? 1.0 : reader.GetDouble(1);
        var metrics = new CrsMetrics(isGeographic, NormalizeMetersPerUnit(metersPerUnit));
        _crsMetricsCache.TryAdd(srid, metrics);
        return metrics;
    }

    // Fallback used only when spatial_ref_sys has no row for the SRID. The primary path derives
    // geographic-ness from the spatial_ref_sys WKT/proj4 above; this fallback gates geodesic
    // ::geography measurement (buffer/area/length via ST_Transform(...,4326)::geography), so it
    // uses the canonical NARROW geodesic-safe bucket rather than the broad geographic
    // list — a geography measurement is only sound for the WGS 84-compatible degree CRSes, and this
    // matches the DuckDB provider's narrow gate. The narrow bucket excludes 4619 (SWEREF99) and
    // 4267 (NAD27, whose degrees are not WGS 84) and includes 4617 (NAD83(CSRS)) / 4759
    // (NAD83(NSRS2007)); the primary spatial_ref_sys-derived path still
    // classifies 4619 correctly, so only the registry-miss fallback is affected.
    private static bool IsLikelyGeographicSrid(int srid)
        => GeographicSridClassifier.IsGeodesicDistanceSafeSrid(srid);
}
