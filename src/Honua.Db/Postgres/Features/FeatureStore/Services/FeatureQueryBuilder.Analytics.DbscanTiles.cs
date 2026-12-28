// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal readonly record struct DbscanParameters(string Eps, string MinPoints);

// DBSCAN over an extent too wide for one ground plane clusters each tile on its own and then joins the tile clusters.
// Every tile also holds the points within twice eps around it, so the neighbours of each point within eps of the tile
// are complete and a core point of one tile is a core point in the next. Tile clusters that share a core point are one
// cluster; a shared border point can lie between two clusters and joins nothing. The overlap is measured from the
// centroid of a shape, so a line or polygon larger than eps can miss a neighbour in the next tile.
internal sealed partial class FeatureQueryBuilder
{
    private static void AppendDbscanTileMembership(StringBuilder sql, DbscanParameters dbscan)
    {
        EnsureParameter(dbscan.Eps);
        AppendDbscanTileRows(sql);
        AppendDbscanTileSources(sql, $"(2 * {dbscan.Eps} / {SqlDouble(AzimuthalGroundPlane.ShortestDegreeOfLatitudeMetres)})");
        sql.Append(CultureInfo.InvariantCulture, $$"""
            , tile_membership AS (
                SELECT t.objectid, t.attributes, t.geom, t.split,
                    r.plane_y::bigint * 100000 + v.plane_x AS plane_id,
                    r.plane_y = t.plane_y AND v.plane_x = t.own_column AS is_home,
                    CASE
                        WHEN t.split IS NOT TRUE THEN COALESCE(t.center_lon_single, 0)
                        ELSE {{NormalizeLongitudeSql("t.origin_lon + (v.plane_x + 0.5) * r.column_deg")}}
                    END AS center_lon,
                    CASE
                        WHEN t.split IS NOT TRUE THEN LEAST(GREATEST(COALESCE(t.mid_lat, 0), -90.0), 90.0)
                        ELSE (r.south + r.north) / 2.0
                    END AS center_lat
                FROM tile_source t
                CROSS JOIN LATERAL generate_series(
                    {{FirstHaloRowSql("t.north_m - t.halo_north_m")}},
                    {{LastHaloRowSql("t.north_m + t.halo_north_m")}}) reached(plane_y)
                JOIN tile_row r ON r.plane_y = reached.plane_y
                CROSS JOIN LATERAL (
                    SELECT t.own_column AS plane_x WHERE r.plane_y = t.plane_y
                    UNION
                    SELECT generate_series(
                        LEAST(GREATEST(floor((t.east_deg + turn - t.halo_deg) / r.column_deg), 0), r.tile_columns)::integer,
                        GREATEST(LEAST(floor((t.east_deg + turn + t.halo_deg) / r.column_deg), r.tile_columns - 1), -1)::integer)
                    FROM unnest(ARRAY[-360.0, 0.0, 360.0]) turn
                    WHERE t.split IS TRUE AND (turn = 0 OR t.halo_deg < 180)
                ) v
            )
            """);
    }

    private static void AppendDbscanTileSources(StringBuilder sql, string haloDegrees)
        => sql.Append(CultureInfo.InvariantCulture, $$"""
            , tile_source AS (
                SELECT g.*, g.ulon - g.origin_lon AS east_deg,
                    COALESCE(LEAST(GREATEST(floor((g.ulon - g.origin_lon) / own.column_deg), 0), own.tile_columns - 1), 0)::integer AS own_column,
                    (g.plane_lat - g.min_y) * g.metres_per_degree_lat AS north_m,
                    {{HaloLongitudeDegreesSql("g.plane_lat", haloDegrees)}} AS halo_deg,
                    {{haloDegrees}} * g.metres_per_degree_lat AS halo_north_m
                FROM grounded g
                JOIN tile_row own ON own.plane_y = g.plane_y
            )
            """);

    // Meridians converge, so a row nearer to a pole has fewer columns and a point there reaches fewer tiles.
    private static void AppendDbscanTileRows(StringBuilder sql)
    {
        var tile = SqlDouble(AzimuthalGroundPlane.PlaneTileMetres);
        sql.Append(CultureInfo.InvariantCulture, $$"""
            , tile_band AS (
                SELECT row_number.plane_y, d.split, d.width_deg,
                    LEAST(GREATEST(d.min_y + row_number.plane_y * {{tile}} / d.metres_per_degree_lat, -90.0), 90.0) AS south,
                    LEAST(GREATEST(d.min_y + (row_number.plane_y + 1) * {{tile}} / d.metres_per_degree_lat, -90.0), 90.0) AS north
                FROM plane_decision d
                CROSS JOIN LATERAL generate_series(
                    0, CASE WHEN d.split THEN GREATEST(ceil(d.height_m / {{tile}})::integer - 1, 0) ELSE 0 END) row_number(plane_y)
            ), tile_row AS (
                SELECT b.plane_y, b.south, b.north, c.tile_columns,
                    GREATEST(b.width_deg, 1e-9) / c.tile_columns AS column_deg
                FROM tile_band b
                CROSS JOIN LATERAL (
                    SELECT CASE
                        WHEN b.split IS NOT TRUE THEN 1
                        ELSE GREATEST(ceil(radians(b.width_deg) * {{SqlDouble(AzimuthalGroundPlane.Wgs84SemiMajorMetres)}}
                            * cos(radians(GREATEST(b.south, -b.north, 0.0))) / {{tile}})::integer, 1)
                    END AS tile_columns
                ) c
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
            ), cluster_pair AS (
                SELECT DISTINCT m1.plane_id AS from_plane_id, m1.local_id AS from_local_id, m2.plane_id, m2.local_id
                FROM shared_core c
                JOIN cluster_member m1 ON m1.objectid = c.objectid
                JOIN cluster_member m2 ON m2.objectid = m1.objectid AND m2.plane_id <> m1.plane_id
            ), cluster_link AS MATERIALIZED (
                SELECT p.*, s.label
                FROM cluster_pair p
                JOIN cluster_seed s ON s.plane_id = p.plane_id AND s.local_id = p.local_id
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

    // Neighbours are counted in the tile a shape lies in. All points of a cell are within eps of each other, so a point in
    // a full cell is a core point without a comparison. For lines and polygons a cell also covers the largest box, and
    // two shapes within eps of each other have box centres no further apart than one cell.
    private static void AppendDbscanSharedCores(StringBuilder sql, DbscanParameters dbscan)
    {
        AppendDbscanNeighbourCells(sql, dbscan);
        sql.Append(CultureInfo.InvariantCulture, $$"""
            , shared_member AS (
                SELECT objectid FROM cluster_member GROUP BY objectid HAVING COUNT(*) > 1
            ), shared_home AS (
                SELECT p.*, f.plane_id IS NOT NULL AS in_full_cell
                FROM shared_member s
                JOIN numbered home ON home.objectid = s.objectid AND home.is_home
                JOIN located p ON p.objectid = home.objectid AND p.plane_id = home.plane_id
                LEFT JOIN full_cell f ON f.plane_id = p.plane_id AND f.cell_x = p.cell_x AND f.cell_y = p.cell_y
            ), shared_core AS (
                SELECT objectid FROM shared_home WHERE in_full_cell
                UNION ALL
                SELECT p.objectid
                FROM shared_home p
                CROSS JOIN LATERAL generate_series(-p.reach, p.reach) dx
                CROSS JOIN LATERAL generate_series(-p.reach, p.reach) dy
                JOIN located n ON n.plane_id = p.plane_id AND n.cell_x = p.cell_x + dx AND n.cell_y = p.cell_y + dy
                WHERE NOT p.in_full_cell AND ST_DWithin(p.geom_m, n.geom_m, {{dbscan.Eps}})
                GROUP BY p.objectid
                HAVING COUNT(*) >= {{dbscan.MinPoints}}
            )
            """);
    }

    private static void AppendDbscanNeighbourCells(StringBuilder sql, DbscanParameters dbscan)
        => sql.Append(CultureInfo.InvariantCulture, $$"""
            , largest_box AS (
                SELECT COALESCE(MAX(sqrt(power(ST_XMax(geom_m) - ST_XMin(geom_m), 2) + power(ST_YMax(geom_m) - ST_YMin(geom_m), 2))), 0) AS diagonal
                FROM local_cluster
            ), neighbour_cell AS (
                SELECT CASE WHEN diagonal = 0 THEN GREATEST({{dbscan.Eps}}, 1.0) / sqrt(2.0) ELSE GREATEST({{dbscan.Eps}}, 1.0) + diagonal END AS size,
                    CASE WHEN diagonal = 0 THEN 2 ELSE 1 END AS reach,
                    diagonal = 0 AND {{dbscan.Eps}} >= 1 AS holds_neighbours
                FROM largest_box
            ), located AS (
                SELECT l.objectid, l.plane_id, l.geom_m, c.reach, c.holds_neighbours,
                    floor((ST_XMin(l.geom_m) + ST_XMax(l.geom_m)) / 2 / c.size)::bigint AS cell_x,
                    floor((ST_YMin(l.geom_m) + ST_YMax(l.geom_m)) / 2 / c.size)::bigint AS cell_y
                FROM local_cluster l
                CROSS JOIN neighbour_cell c
                WHERE l.split IS TRUE
            ), full_cell AS (
                SELECT plane_id, cell_x, cell_y
                FROM located
                WHERE holds_neighbours
                GROUP BY plane_id, cell_x, cell_y
                HAVING COUNT(*) >= {{dbscan.MinPoints}}
            )
            """);

    // The widest longitude difference two points this far apart can have when one lies at the given latitude; all of
    // them when the distance reaches a pole.
    private static string HaloLongitudeDegreesSql(string latitudeSql, string haloDegrees)
        => $"(CASE WHEN abs({latitudeSql}) + {haloDegrees} >= 90 THEN 360 "
            + $"ELSE 2 * degrees(asin(LEAST(1.0, sin(radians({haloDegrees}) / 2) / cos(radians(abs({latitudeSql}) + {haloDegrees}))))) END)";

    private static string FirstHaloRowSql(string haloStart)
        => $"LEAST(t.plane_y, GREATEST(COALESCE(floor(({haloStart}) / {SqlDouble(AzimuthalGroundPlane.PlaneTileMetres)}), t.plane_y), 0)::integer) * t.split::integer";

    private static string LastHaloRowSql(string haloEnd)
        => $"GREATEST(t.plane_y, LEAST(COALESCE(floor(({haloEnd}) / {SqlDouble(AzimuthalGroundPlane.PlaneTileMetres)}), t.plane_y), "
            + $"ceil(t.height_m / {SqlDouble(AzimuthalGroundPlane.PlaneTileMetres)}) - 1)::integer) * t.split::integer";

    private static void EnsureParameter(string parameter)
    {
        if (parameter is not ['$', ..] || !parameter[1..].All(char.IsAsciiDigit))
        {
            throw new ArgumentOutOfRangeException(nameof(parameter));
        }
    }
}
