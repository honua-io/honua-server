// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// A stored row whose ordinates cannot be transformed, clipped or encoded would fail the whole
// statement, so it is served with no geometry instead. Pass the stored column, not a computed
// expression: the guard reads it several times.
internal static class FiniteGeometrySql
{
    public static string NullIfNonFinite(string column)
        => $"CASE WHEN {IsFinite(column)} THEN {column} END";

    // Longitude and latitude beyond their range make PROJ fail the whole statement when projecting.
    public static string NullIfNonFiniteOrOutsideGeographicRange(string column)
        => $"CASE WHEN {IsFinite(column)} AND ST_XMin({column}) >= -180 AND ST_XMax({column}) <= 180 "
            + $"AND ST_YMin({column}) >= -90 AND ST_YMax({column}) <= 90 THEN {column} END";

    // The bounding box skips a NaN after the first vertex, but the 3D perimeter and length sum every
    // vertex, so any non-finite ordinate makes the sum non-finite, and a non-finite sum times zero is
    // NaN. A point's own ordinates and a multipoint's centroid cover the shapes without length. An
    // empty geometry sums to NULL and is kept.
    private static string IsFinite(string column)
        => $"COALESCE((ST_3DPerimeter({column}) + ST_3DLength({column}) "
            + $"+ ST_XMin({column}) + ST_XMax({column}) + ST_YMin({column}) + ST_YMax({column}) "
            + $"+ ST_ZMin({column}) + ST_ZMax({column}) "
            + $"+ CASE ST_GeometryType({column}) "
            + $"WHEN 'ST_Point' THEN ST_X({column}) + ST_Y({column}) + COALESCE(ST_Z({column}), 0) + COALESCE(ST_M({column}), 0) "
            + $"WHEN 'ST_MultiPoint' THEN ST_X(ST_Centroid({column})) + ST_Y(ST_Centroid({column})) "
            + "ELSE 0 END) * 0, 0) = 0";
}
