// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// A stored row whose ordinates cannot be transformed, clipped or encoded would fail the whole
// statement, so it is served with no geometry instead. Each guard evaluates its input once.
internal static class FiniteGeometrySql
{
    // The bounding box skips a NaN after the first vertex, but the 3D perimeter and length sum every
    // vertex, and a multipoint's centroid averages them, so any non-finite ordinate makes the sum
    // non-finite. An empty geometry sums to NULL and is kept.
    public static string NullIfNonFinite(string geometry)
        => KeepWhen(
            geometry,
            "ordinates IS NULL OR (ordinates > '-Infinity'::float8 AND ordinates < 'Infinity'::float8)",
            "ST_3DPerimeter(guarded) + ST_3DLength(guarded) + ST_XMin(guarded) + ST_XMax(guarded) "
                + "+ ST_YMin(guarded) + ST_YMax(guarded) "
                + "+ CASE WHEN ST_Dimension(guarded) = 0 THEN ST_X(ST_Centroid(guarded)) + ST_Y(ST_Centroid(guarded)) ELSE 0 END");

    // Longitude and latitude beyond their range make PROJ fail the whole statement when projecting.
    // Web Mercator output clips to its latitude band instead (DatumTransformSql).
    public static string NullIfOutsideGeographicRange(string geometry)
        => KeepWhen(
            geometry,
            "ordinates",
            "ST_XMin(guarded) >= -180 AND ST_XMax(guarded) <= 180 AND ST_YMin(guarded) >= -90 AND ST_YMax(guarded) <= 90");

    private static string KeepWhen(string geometry, string condition, string ordinates)
        => $"(SELECT CASE WHEN {condition} THEN guarded END "
            + $"FROM (SELECT guarded, {ordinates} AS ordinates FROM (SELECT {geometry} AS guarded) AS input) AS measured)";
}
