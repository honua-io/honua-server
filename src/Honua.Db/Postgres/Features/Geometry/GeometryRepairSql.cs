// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Geometry;

// The one repair rule for geometry entering Honua in bulk. The structure method fixes each shell and hole on its
// own and cuts the holes from the area they lie in, so a repair never gains area the way the default linework
// method can. Only invalid geometry is repaired, because the repair drops M ordinates.
// Below GEOS 3.10, which some supported PostGIS images still bundle, ST_MakeValid silently ignores the method
// parameter, so there polygons and multipolygons get the structure rule polygon by polygon; geometry collections
// and non-polygonal geometry get the linework method.
internal static class GeometryRepairSql
{
    public const string GeosSupportsStructureMethod =
        @"(regexp_match(postgis_geos_version(), '^(\d+)\.(\d+)'))::int[] >= ARRAY[3, 10]";

    public static string RepairedWhenInvalid(string geometry)
        => $"CASE WHEN ST_IsValid({geometry}) THEN {geometry} "
            + $"WHEN {GeosSupportsStructureMethod} THEN ST_MakeValid({geometry}, 'method=structure') "
            + $"WHEN ST_GeometryType({geometry}) IN ('ST_Polygon', 'ST_MultiPolygon') THEN {StructureRepairByRings(geometry)} "
            + $"ELSE ST_MakeValid({geometry}) END";

    // Each polygon keeps its own shell minus its own holes before the polygons are unioned, so a hole never removes
    // area that another polygon of the same multipolygon covers.
    public static string StructureRepairByRings(string geometry)
        => "(SELECT COALESCE(ST_Union(repaired_polygon), "
            + $"ST_SetSRID('POLYGON EMPTY'::geometry, ST_SRID({geometry}))) "
            + "FROM (SELECT COALESCE(ST_Difference(shell, holes), shell) AS repaired_polygon "
            + "FROM (SELECT "
            + "ST_Union(ST_CollectionExtract(ST_MakeValid(ring.geom), 3)) FILTER (WHERE ring.path[1] = 0) AS shell, "
            + "ST_Union(ST_CollectionExtract(ST_MakeValid(ring.geom), 3)) FILTER (WHERE ring.path[1] > 0) AS holes "
            + $"FROM ST_Dump({geometry}) AS polygon, ST_DumpRings(polygon.geom) AS ring "
            + "GROUP BY polygon.path) AS polygon_rings) AS repaired_polygons)";
}
