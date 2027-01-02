// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal static class AreaOfUseSql
{
    // The box widens by the margin, stays inside the poles unless the area of use itself reaches one, and
    // spans every longitude when the area of use crosses the antimeridian.
    internal static string BoxWithinWorld(int srid, double marginDegrees)
    {
        var margin = Text(marginDegrees);
        return BoxFrom(
            srid.ToString(CultureInfo.InvariantCulture),
            marginDegrees,
            ($"CASE WHEN u.w > u.e OR u.e - u.w + 2 * {margin} >= 360 THEN -180 ELSE GREATEST(u.w - {margin}, -180) END",
             $"CASE WHEN u.w > u.e OR u.e - u.w + 2 * {margin} >= 360 THEN 180 ELSE LEAST(u.e + {margin}, 180) END"));
    }

    // Longitudes run past 180 degrees instead of stopping there, so the caller compares them modulo 360.
    internal static string UnwrappedBox(string sridSql, double marginDegrees)
    {
        var margin = Text(marginDegrees);
        const string East = "(u.e + CASE WHEN u.w > u.e THEN 360 ELSE 0 END)";
        return BoxFrom(
            $"' || ({sridSql})::integer || '",
            marginDegrees,
            ($"CASE WHEN {East} - u.w + 2 * {margin} >= 360 THEN -180 ELSE u.w - {margin} END",
             $"CASE WHEN {East} - u.w + 2 * {margin} >= 360 THEN 180 ELSE {East} + {margin} END"));
    }

    private static string BoxFrom(string sridInLookup, double marginDegrees, (string West, string East) longitudes)
    {
        var margin = Text(marginDegrees);
        var polar = Text(DatumTransformSql.PolarLatitudeLimit);
        return $"SELECT ST_MakeEnvelope({longitudes.West}, "
            + $"GREATEST(u.s - {margin}, LEAST(u.s, -{polar})), "
            + $"{longitudes.East}, "
            + $"LEAST(u.n + {margin}, GREATEST(u.n, {polar}))) AS box "
            + $"FROM ({Bounds(sridInLookup)}) u WHERE u.w IS NOT NULL";
    }

    // PostGIS 3.4 and later read the area of use from the PROJ database through postgis_srs. Older
    // PostGIS lacks the function, and a direct call would fail the whole statement while it is parsed, so
    // the lookup runs as a dynamic query only when the function exists; otherwise there is no box and the
    // plain transform applies. A null SRID skips the lookup.
    private static string Bounds(string sridInLookup)
        => $"SELECT {Ordinate("w")}, {Ordinate("s")}, {Ordinate("e")}, {Ordinate("n")} "
            + "FROM (SELECT query_to_xml("
            + "'SELECT ST_X(p.point_sw) AS w, ST_Y(p.point_sw) AS s, ST_X(p.point_ne) AS e, ST_Y(p.point_ne) AS n "
            + "FROM spatial_ref_sys r CROSS JOIN LATERAL postgis_srs(r.auth_name::text, r.auth_srid::text) p "
            + $"WHERE r.srid = {sridInLookup} AND r.auth_name IS NOT NULL "
            + "AND p.point_sw IS NOT NULL AND p.point_ne IS NOT NULL LIMIT 1', false, false, '') AS doc "
            + "WHERE to_regproc('postgis_srs') IS NOT NULL) x";

    private static string Ordinate(string name)
        => $"(xpath('/table/row/{name}/text()', x.doc))[1]::text::float8 AS {name}";

    private static string Text(double degrees) => degrees.ToString(CultureInfo.InvariantCulture);
}
