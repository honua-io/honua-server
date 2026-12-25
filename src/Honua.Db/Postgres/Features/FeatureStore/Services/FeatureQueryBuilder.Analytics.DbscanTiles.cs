// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal readonly record struct DbscanParameters(string Eps, string MinPoints);

// DBSCAN over an extent too wide for one ground plane clusters each tile on its own and then joins the tile clusters.
// Every tile also holds the points within twice eps around it, so the neighbours of each point within eps of the tile
// are complete and a core point of one tile is a core point in the next. Tile clusters that share a core point are one
// cluster; a shared border point can lie between two clusters and joins nothing.
internal sealed partial class FeatureQueryBuilder
{
    private static void AppendDbscanTileMembership(StringBuilder sql, DbscanParameters dbscan)
    {
        EnsureParameter(dbscan.Eps);
        var tile = SqlDouble(AzimuthalGroundPlane.PlaneTileMetres);
        var haloDegrees = $"(2 * {dbscan.Eps} / {SqlDouble(AzimuthalGroundPlane.ShortestDegreeOfLatitudeMetres)})";
        sql.Append(CultureInfo.InvariantCulture, $$"""
            , tile_membership AS (
                SELECT t.objectid, t.attributes, t.geom, t.split,
                    v.plane_x::bigint * 100000 + v.plane_y::bigint AS plane_id,
                    CASE
                        WHEN t.split IS NOT TRUE THEN COALESCE(t.center_lon_single, 0)
                        ELSE {{NormalizeLongitudeSql("t.origin_lon + (v.plane_x + 0.5) * " + tile + " / GREATEST(t.metres_per_degree_lon, 1.0)")}}
                    END AS center_lon,
                    CASE
                        WHEN t.split IS NOT TRUE THEN LEAST(GREATEST(COALESCE(t.mid_lat, 0), -90.0), 90.0)
                        ELSE {{ClippedTileCenterLatitudeSql(
                            "t.min_y + v.plane_y * " + tile + " / GREATEST(t.metres_per_degree_lat, 1.0)",
                            "t.min_y + (v.plane_y + 1) * " + tile + " / GREATEST(t.metres_per_degree_lat, 1.0)")}}
                    END AS center_lat
                FROM (
                    SELECT g.*,
                        (g.ulon - g.origin_lon) * GREATEST(g.metres_per_degree_lon, 1.0) AS east_m,
                        (g.plane_lat - g.min_y) * g.metres_per_degree_lat AS north_m,
                        {{HaloLongitudeDegreesSql("g.plane_lat", haloDegrees)}} * GREATEST(g.metres_per_degree_lon, 1.0) AS halo_east_m,
                        {{haloDegrees}} * g.metres_per_degree_lat AS halo_north_m
                    FROM grounded g
                ) t
                CROSS JOIN LATERAL (
                    SELECT plane_x, plane_y
                    FROM generate_series(
                        {{FirstHaloTileSql("t.plane_x", "t.east_m - t.halo_east_m")}},
                        {{LastHaloTileSql("t.plane_x", "t.east_m + t.halo_east_m", "t.width_m")}}) plane_x
                    CROSS JOIN generate_series(
                        {{FirstHaloTileSql("t.plane_y", "t.north_m - t.halo_north_m")}},
                        {{LastHaloTileSql("t.plane_y", "t.north_m + t.halo_north_m", "t.height_m")}}) plane_y
                ) v
            )
            """);
    }

    private static void AppendDbscanLabelMerge(StringBuilder sql, string clusterExpression, DbscanParameters dbscan)
    {
        EnsureParameter(dbscan.Eps);
        EnsureParameter(dbscan.MinPoints);
        sql.Append(CultureInfo.InvariantCulture, $$"""
            , local_cluster AS (
                SELECT objectid, attributes, geom, geom_m, plane_id, split, {{clusterExpression}} AS local_id
                FROM projected
            ), cluster_member AS (
                SELECT objectid, plane_id, local_id
                FROM local_cluster
                WHERE local_id IS NOT NULL
            )
            """);
        AppendDbscanSharedCores(sql, dbscan);
        AppendMergedClusterLabels(sql);
    }

    private static void AppendMergedClusterLabels(StringBuilder sql)
        => sql.Append("""
            , cluster_seed AS (
                SELECT plane_id, local_id, MIN(objectid) AS label
                FROM cluster_member
                GROUP BY plane_id, local_id
            ), cluster_link AS (
                SELECT DISTINCT m1.plane_id AS from_plane_id, m1.local_id AS from_local_id, s2.plane_id, s2.local_id, s2.label
                FROM shared_core c
                JOIN cluster_member m1 ON m1.objectid = c.objectid
                JOIN cluster_member m2 ON m2.objectid = m1.objectid AND m2.plane_id <> m1.plane_id
                JOIN cluster_seed s2 ON s2.plane_id = m2.plane_id AND s2.local_id = m2.local_id
            ), cluster_walk AS (
                SELECT plane_id, local_id, label FROM cluster_seed
                UNION
                SELECT k.plane_id, k.local_id, w.label
                FROM cluster_walk w
                JOIN cluster_link k ON k.from_plane_id = w.plane_id AND k.from_local_id = w.local_id
                WHERE w.label < k.label
            ), cluster_label AS (
                SELECT plane_id, local_id, MIN(label) AS label
                FROM cluster_walk
                GROUP BY plane_id, local_id
            ), src AS (
                SELECT DISTINCT ON (l.objectid) l.objectid, l.attributes, l.geom,
                    CASE
                        WHEN l.split IS NOT TRUE THEN l.local_id::bigint
                        ELSE lab.label
                    END AS cluster_id
                FROM local_cluster l
                LEFT JOIN cluster_label lab ON lab.plane_id = l.plane_id AND lab.local_id = l.local_id
                ORDER BY l.objectid, lab.label NULLS LAST
            )
            """);

    // Neighbours are counted in the tile a point lies in. Two geometries within eps of each other have box centres no
    // further apart than one cell, so only the surrounding cells are compared.
    private static void AppendDbscanSharedCores(StringBuilder sql, DbscanParameters dbscan)
        => sql.Append(CultureInfo.InvariantCulture, $$"""
            , neighbour_cell AS (
                SELECT GREATEST({{dbscan.Eps}}, 1.0)
                    + COALESCE(MAX(sqrt(power(ST_XMax(geom_m) - ST_XMin(geom_m), 2) + power(ST_YMax(geom_m) - ST_YMin(geom_m), 2))), 0) AS size
                FROM local_cluster
            ), located AS (
                SELECT l.objectid, l.plane_id, l.geom_m,
                    floor((ST_XMin(l.geom_m) + ST_XMax(l.geom_m)) / 2 / c.size)::bigint AS cell_x,
                    floor((ST_YMin(l.geom_m) + ST_YMax(l.geom_m)) / 2 / c.size)::bigint AS cell_y
                FROM local_cluster l
                CROSS JOIN neighbour_cell c
                WHERE l.split IS TRUE
            ), shared_member AS (
                SELECT objectid FROM cluster_member GROUP BY objectid HAVING COUNT(*) > 1
            ), shared_core AS (
                SELECT p.objectid
                FROM shared_member s
                JOIN grounded home ON home.objectid = s.objectid
                JOIN located p ON p.objectid = home.objectid AND p.plane_id = home.plane_id
                CROSS JOIN generate_series(-1, 1) dx
                CROSS JOIN generate_series(-1, 1) dy
                JOIN located n ON n.plane_id = p.plane_id AND n.cell_x = p.cell_x + dx AND n.cell_y = p.cell_y + dy
                WHERE ST_DWithin(p.geom_m, n.geom_m, {{dbscan.Eps}})
                GROUP BY p.objectid
                HAVING COUNT(*) >= {{dbscan.MinPoints}}
            )
            """);

    // The widest longitude difference two points this far apart can have when one lies at the given latitude; all of
    // them when the distance reaches a pole.
    private static string HaloLongitudeDegreesSql(string latitudeSql, string haloDegrees)
        => $"(CASE WHEN abs({latitudeSql}) + {haloDegrees} >= 90 THEN 360 "
            + $"ELSE 2 * degrees(asin(LEAST(1.0, sin(radians({haloDegrees}) / 2) / cos(radians(abs({latitudeSql}) + {haloDegrees}))))) END)";

    private static string FirstHaloTileSql(string ownTile, string haloStart)
        => $"LEAST({ownTile}, GREATEST(COALESCE(floor(({haloStart}) / {SqlDouble(AzimuthalGroundPlane.PlaneTileMetres)}), {ownTile}), 0)::integer) * t.split::integer";

    private static string LastHaloTileSql(string ownTile, string haloEnd, string extent)
        => $"GREATEST({ownTile}, LEAST(COALESCE(floor(({haloEnd}) / {SqlDouble(AzimuthalGroundPlane.PlaneTileMetres)}), {ownTile}), "
            + $"ceil({extent} / {SqlDouble(AzimuthalGroundPlane.PlaneTileMetres)}) - 1)::integer) * t.split::integer";

    private static void EnsureParameter(string parameter)
    {
        if (parameter is not ['$', ..] || !parameter[1..].All(char.IsAsciiDigit))
        {
            throw new ArgumentOutOfRangeException(nameof(parameter));
        }
    }
}
