// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// A stored row whose ordinates cannot be transformed, clipped or encoded would fail the whole
// statement, so it is served with no geometry instead. Pass the stored column, not a computed
// expression: the guard reads it several times.
internal static class FiniteGeometrySql
{
    public static string NullIfNonFinite(string column)
        => NullUnless(IsFinite(column), column);

    // The bounding box skips a NaN after the first vertex, but the 3D perimeter and length sum every
    // vertex, so any non-finite ordinate makes the sum non-finite, and a non-finite sum times zero is
    // NaN. A point's own ordinates and a multipoint's centroid cover the shapes without length. An
    // empty geometry sums to NULL and is kept.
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
        => $"COALESCE((ST_3DPerimeter({column}) + ST_3DLength({column}) "
            + $"+ ST_XMin({bounds}) + ST_XMax({bounds}) + ST_YMin({bounds}) + ST_YMax({bounds}) "
            + $"+ ST_ZMin({bounds}) + ST_ZMax({bounds}) "
            + $"+ CASE ST_GeometryType({column}) "
            + $"WHEN 'ST_MultiPoint' THEN ST_X(ST_Centroid({column})) + ST_Y(ST_Centroid({column})) "
            + "ELSE 0 END) * 0, 0) = 0";

    // The planner prices the perimeter, length and centroid of IsFinite highly enough to move a
    // page of points onto a parallel plan; a point's own ordinates are priced as cheap column reads.
    public static string IsFinitePoint(string column)
        => $"COALESCE(({PointOrdinateSum(column)}) * 0, 0) = 0";

    private static string PointOrdinateSum(string column)
        => $"ST_X({column}) + ST_Y({column}) + COALESCE(ST_Z({column}), 0) + COALESCE(ST_M({column}), 0)";

    // Longitude and latitude beyond their range make PROJ fail the whole statement when projecting.
    public static string IsInsideGeographicRange(string column)
        => $"ST_XMin({column}) >= -180 AND ST_XMax({column}) <= 180 AND ST_YMin({column}) >= -90 AND ST_YMax({column}) <= 90";

    public const string OmittedByteaSentinel = "''::bytea";

    public const string OmittedPointSentinel = "'(NaN,NaN)'::pg_catalog.point";

    public static string NullUnless(string condition, string expression)
        => $"CASE WHEN {condition} THEN {expression} END";

    public static string OmittedPointUnless(string column, string condition, string expression)
        => $"CASE WHEN {condition} THEN {expression} WHEN {column} IS NOT NULL THEN {OmittedPointSentinel} END";

    public static string CoalesceOmittedSentinel(string column, string encodedExpression, string sentinel)
        => $"COALESCE({encodedExpression}, CASE WHEN {column} IS NOT NULL THEN {sentinel} END)";
}
