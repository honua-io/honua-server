// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Geometry;

// The one repair rule for geometry entering Honua in bulk. The structure method fixes each shell and hole on its
// own and cuts the holes from the area they lie in, so a repair never gains area the way the default linework
// method can. Only invalid geometry is repaired, because the repair drops M ordinates.
// Below GEOS 3.10, which some supported PostGIS images still bundle, ST_MakeValid silently ignores the method
// parameter, so there the structure rule is applied ring by ring.
internal static class GeometryRepairSql
{
    private const string GeosSupportsStructureMethod =
        @"(regexp_match(postgis_geos_version(), '^(\d+)\.(\d+)'))::int[] >= ARRAY[3, 10]";

    public static string RepairedWhenInvalid(string geometry)
        => $"CASE WHEN ST_IsValid({geometry}) THEN {geometry} "
            + $"WHEN {GeosSupportsStructureMethod} THEN ST_MakeValid({geometry}, 'method=structure') "
            + $"WHEN ST_GeometryType({geometry}) IN ('ST_Polygon', 'ST_MultiPolygon') THEN {StructureRepairByRings(geometry)} "
            + $"ELSE ST_MakeValid({geometry}) END";

    public static string StructureRepairByRings(string geometry)
        => "(SELECT COALESCE(ST_Difference(shells, holes), shells, "
            + $"ST_SetSRID('POLYGON EMPTY'::geometry, ST_SRID({geometry}))) "
            + "FROM (SELECT "
            + "ST_Union(ST_CollectionExtract(ST_MakeValid(ring.geom), 3)) FILTER (WHERE ring.path[1] = 0) AS shells, "
            + "ST_Union(ST_CollectionExtract(ST_MakeValid(ring.geom), 3)) FILTER (WHERE ring.path[1] > 0) AS holes "
            + $"FROM ST_Dump({geometry}) AS part, ST_DumpRings(part.geom) AS ring) AS rings)";
}
