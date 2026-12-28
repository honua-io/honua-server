-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Pure-SQL reproducible answer key for the geoprocessing conformance matrix (sdk_conformance_gp).

CREATE OR REPLACE FUNCTION pg_temp.gp_ids_sha256(ids bigint[]) RETURNS text
LANGUAGE sql IMMUTABLE AS $$
    SELECT encode(sha256(convert_to(COALESCE(string_agg(id::text, ',' ORDER BY id), ''), 'UTF8')), 'hex')
    FROM unnest(ids) AS id
$$;

CREATE OR REPLACE FUNCTION pg_temp.gp_summary(ids bigint[]) RETURNS jsonb
LANGUAGE sql IMMUTABLE AS $$
    SELECT jsonb_build_object(
        'count', COALESCE(array_length(ids, 1), 0),
        'idsSha256', pg_temp.gp_ids_sha256(ids))
$$;

CREATE OR REPLACE FUNCTION pg_temp.gp_empty() RETURNS jsonb
LANGUAGE sql IMMUTABLE AS $$
    SELECT pg_temp.gp_summary(ARRAY[]::bigint[])
$$;

CREATE OR REPLACE TEMPORARY VIEW gp_answer_key AS
SELECT jsonb_build_object(
    'keyVersion', 1,
    'service', jsonb_build_object(
        'name', 'sdk_conformance_gp',
        'layers', (
            SELECT jsonb_agg(jsonb_build_object('id', l.layer_id, 'order', sl.layer_order, 'name', l.layer_name, 'srid', l.srid)
                             ORDER BY sl.layer_order)
            FROM honua.service_layers AS sl
            JOIN honua.layers AS l USING (layer_id)
            WHERE sl.service_name = 'sdk_conformance_gp')),
    'layers', jsonb_build_object(
        'gp_points', jsonb_build_object(
            'storedCount', (SELECT count(*) FROM honua.features WHERE layer_id = 72101),
            'count', (SELECT count(*) FROM honua.features WHERE layer_id = 72101 AND attributes ->> 'visibility' = 'public')),
        'gp_zones_utm', jsonb_build_object(
            'count', (SELECT count(*) FROM honua.features WHERE layer_id = 72102)),
        'gp_zones_north_first', jsonb_build_object(
            'count', (SELECT count(*) FROM honua.features WHERE layer_id = 72103)),
        'gp_editable', jsonb_build_object(
            'count', (SELECT count(*) FROM honua.features WHERE layer_id = 72104))),
    'tools', jsonb_build_object(
        'bufferAggregate', jsonb_build_object(
            'filtered', (
                SELECT pg_temp.gp_summary(array_agg(objectid))
                FROM honua.features
                WHERE layer_id = 72101
                  AND attributes ->> 'visibility' = 'public'
                  AND (attributes ->> 'amount')::bigint >= 40),
            'projected', (
                SELECT jsonb_build_object(
                    'count', count(*),
                    'groups', jsonb_agg(jsonb_build_object('active', active, 'rowCount', row_count) ORDER BY active))
                FROM (
                    SELECT (attributes ->> 'active')::boolean AS active, count(*) AS row_count
                    FROM honua.features WHERE layer_id = 72102 GROUP BY 1) AS grouped),
            'empty', pg_temp.gp_empty()),
        'spatialJoin', jsonb_build_object(
            'activeCarried', (
                SELECT jsonb_build_object(
                    'count', count(*),
                    'idsSha256', pg_temp.gp_ids_sha256(array_agg(p.objectid)),
                    'carried', jsonb_agg(jsonb_build_object(
                        'objectid', p.objectid,
                        'zone_code', z.attributes ->> 'zone_code',
                        'zone_label', z.attributes ->> 'zone_label') ORDER BY p.objectid))
                FROM honua.features AS p
                JOIN honua.features AS z
                  ON z.layer_id = 72102
                 AND (z.attributes ->> 'active')::boolean = true
                 AND ST_Intersects(ST_Transform(p.geometry, 26904), z.geometry)
                WHERE p.layer_id = 72101
                  AND p.attributes ->> 'visibility' = 'public'),
            'empty', pg_temp.gp_empty()),
        'featureProject', jsonb_build_object(
            'northFirstTo4326', (
                SELECT jsonb_build_object(
                    'count', count(*),
                    'targetSrid', 4326,
                    'idsSha256', pg_temp.gp_ids_sha256(array_agg(objectid)))
                FROM honua.features WHERE layer_id = 72103),
            'empty', pg_temp.gp_empty()),
        'copyFeatures', jsonb_build_object(
            'filteredSelection', (
                SELECT pg_temp.gp_summary(array_agg(objectid))
                FROM honua.features
                WHERE layer_id = 72101
                  AND attributes ->> 'visibility' = 'public'
                  AND (attributes ->> 'amount')::bigint >= 40
                  AND objectid BETWEEN 721100001 AND 721100010),
            'empty', pg_temp.gp_empty()),
        'enrich', jsonb_build_object(
            'filteredZones', (
                SELECT jsonb_build_object(
                    'count', count(*),
                    'idsSha256', pg_temp.gp_ids_sha256(array_agg(p.objectid)),
                    'weightSum', sum((z.attributes ->> 'weight')::bigint))
                FROM honua.features AS p
                JOIN honua.features AS z
                  ON z.layer_id = 72102
                 AND ST_Intersects(ST_Transform(p.geometry, 26904), z.geometry)
                WHERE p.layer_id = 72101
                  AND p.attributes ->> 'visibility' = 'public'
                  AND (p.attributes ->> 'amount')::bigint >= 40),
            'empty', pg_temp.gp_empty()),
        'dissolve', jsonb_build_object(
            'byActive', (
                SELECT jsonb_build_object(
                    'count', count(*),
                    'activeValues', jsonb_agg(active ORDER BY active))
                FROM (SELECT DISTINCT (attributes ->> 'active')::boolean AS active
                      FROM honua.features WHERE layer_id = 72102) AS d),
            'empty', pg_temp.gp_empty()),
        'simplifyLayer', jsonb_build_object(
            'projected', (
                SELECT jsonb_build_object(
                    'count', count(*),
                    'idsSha256', pg_temp.gp_ids_sha256(array_agg(objectid)))
                FROM honua.features WHERE layer_id = 72102),
            'empty', pg_temp.gp_empty()),
        'cluster', jsonb_build_object(
            'visible', (
                SELECT pg_temp.gp_summary(array_agg(objectid))
                FROM honua.features
                WHERE layer_id = 72101 AND attributes ->> 'visibility' = 'public'),
            'empty', pg_temp.gp_empty()),
        'deleteFeatures', jsonb_build_object(
            'closedSelected', (
                SELECT pg_temp.gp_summary(array_agg(objectid))
                FROM honua.features
                WHERE layer_id = 72104
                  AND attributes ->> 'status' = 'closed'
                  AND objectid BETWEEN 721400001 AND 721400005),
            'empty', pg_temp.gp_empty()),
        'calculateField', jsonb_build_object(
            'openSelected', (
                SELECT jsonb_build_object(
                    'count', count(*),
                    'idsSha256', pg_temp.gp_ids_sha256(array_agg(objectid)),
                    'updatedAmountSum', sum((attributes ->> 'amount')::bigint + 5))
                FROM honua.features
                WHERE layer_id = 72104
                  AND attributes ->> 'status' = 'open'
                  AND objectid BETWEEN 721400001 AND 721400005),
            'empty', pg_temp.gp_empty()))
) AS document;
