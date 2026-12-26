// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// A stored row whose ordinates cannot be transformed, clipped or encoded would fail the whole
// statement, so it is served with no geometry instead. Pass the stored column, not a computed
// expression: the guard reads it several times.
internal static class FiniteGeometrySql
{
    // A bounding box can skip a late NaN. Length and perimeter also visit interior vertices,
    // while points use their ordinates and multipoints use their centroid. Multiply each value
    // by zero before adding so even very large finite values cannot overflow the sum. Infinity
    // and NaN yield NaN. A NULL result keeps an empty geometry.
    public static string IsFinite(string column)
        => IsFinite(column, IsFiniteNonPoint(column, column));

    // Each extremum implicitly casts the entire geometry to box3d. OFFSET 0 keeps PostgreSQL
    // from inlining the cast six times. Use the correlated projection only on bounded pages.
    public static string IsFiniteWithSharedBounds(string column)
        => IsFinite(column, $"(SELECT {IsFiniteNonPoint("checked.shape", "checked.bounds")} "
            + $"FROM (SELECT {column} AS shape, {column}::box3d AS bounds OFFSET 0) AS checked)");

    private static string IsFinite(string column, string nonPoint)
        => $"CASE ST_GeometryType({column}) WHEN 'ST_Point' THEN {IsFinitePoint(column)} "
            + $"ELSE {nonPoint} END";

    private static string IsFiniteNonPoint(string column, string bounds)
        => $"COALESCE(ST_3DPerimeter({column}) * 0 + ST_3DLength({column}) * 0 "
            + $"+ ST_XMin({bounds}) * 0 + ST_XMax({bounds}) * 0 "
            + $"+ ST_YMin({bounds}) * 0 + ST_YMax({bounds}) * 0 "
            + $"+ ST_ZMin({bounds}) * 0 + ST_ZMax({bounds}) * 0 "
            + $"+ CASE ST_GeometryType({column}) "
            + $"WHEN 'ST_MultiPoint' THEN ST_X(ST_Centroid({column})) * 0 + ST_Y(ST_Centroid({column})) * 0 "
            + "ELSE 0 END, 0) = 0";

    // The planner prices the perimeter, length and centroid of IsFinite highly enough to move a
    // page of points onto a parallel plan; a point's own ordinates are priced as cheap column reads.
    // NaN represents a missing measure, so M only rejects Infinity/-Infinity (matching WithMeasureCheck).
    public static string IsFinitePoint(string column)
        => $"COALESCE(ST_X({column}) * 0 + ST_Y({column}) * 0 "
            + $"+ COALESCE(ST_Z({column}), 0) * 0, 0) = 0"
            + $" AND COALESCE(ST_M({column}), 0) NOT IN ('Infinity'::float8, '-Infinity'::float8)";

    // Length, perimeter and box3d do not examine M. NaN represents a missing measure.
    // Only expand measured non-points. The point guard already checks its single M.
    public static Func<string, string> WithMeasureCheck(Func<string, string> spatialCheck)
        => column => spatialCheck(column)
            + $" AND CASE WHEN ST_Zmflag({column}) IN (1, 3) AND ST_GeometryType({column}) <> 'ST_Point' "
            + $"THEN NOT EXISTS (SELECT 1 FROM ST_DumpPoints({column}) AS vertex "
            + "WHERE ST_M(vertex.geom) IN ('Infinity'::float8, '-Infinity'::float8)) ELSE TRUE END";

    // Coordinates far beyond their range make PROJ fail the whole statement when projecting. A longitude
    // up to one turn away still names a place: see DatumTransformSql.TurnIntoLongitudeRange.
    public static string IsNearGeographicRange(string column)
        => $"ST_XMin({column}) >= -540 AND ST_XMax({column}) <= 540 AND ST_YMin({column}) >= -90 AND ST_YMax({column}) <= 90";

    public const string OmittedByteaSentinel = "''::bytea";

    public const string OmittedPointSentinel = "'(NaN,NaN)'::pg_catalog.point";

    public static string NullUnless(string condition, string expression)
        => $"CASE WHEN {condition} THEN {expression} END";

    public static string OmittedPointUnless(string column, string condition, string expression)
        => $"CASE WHEN {condition} THEN {expression} WHEN {column} IS NOT NULL THEN {OmittedPointSentinel} END";

    public static string CoalesceOmittedSentinel(string column, string encodedExpression, string sentinel)
        => $"COALESCE({encodedExpression}, CASE WHEN {column} IS NOT NULL THEN {sentinel} END)";
}
