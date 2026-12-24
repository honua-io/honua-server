-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- The answer key as one JSON document, computed from stored rows only. Values that can exceed
-- 2^53, and decimal sums, are strings so that no JSON reader rounds them.

CREATE FUNCTION pg_temp.ids_sha256(ids bigint[]) RETURNS text
LANGUAGE sql IMMUTABLE AS $$
    SELECT encode(sha256(convert_to(COALESCE(string_agg(id::text, ',' ORDER BY id), ''), 'UTF8')), 'hex')
    FROM unnest(ids) AS id
$$;

CREATE FUNCTION pg_temp.ordered_ids_sha256(ids bigint[]) RETURNS text
LANGUAGE sql IMMUTABLE AS $$
    SELECT encode(sha256(convert_to(COALESCE(array_to_string(ids, ','), ''), 'UTF8')), 'hex')
$$;

-- The vertices of one ring without the closing vertex that repeats the first.
CREATE FUNCTION pg_temp.vertices(shape geometry, target_srid integer, digits integer) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT jsonb_agg(jsonb_build_array(
        round(ST_X(vertex.geom)::numeric, digits),
        round(ST_Y(vertex.geom)::numeric, digits)) ORDER BY vertex.path)
    FROM ST_DumpPoints(ST_Transform(shape, target_srid)) AS vertex
    WHERE vertex.path[2] < ST_NPoints(shape)
$$;

CREATE FUNCTION pg_temp.layer_totals(target_layer_id integer) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT jsonb_build_object(
        'count', count(*),
        'idsSha256', pg_temp.ids_sha256(array_agg(objectid)))
    FROM honua.features
    WHERE layer_id = target_layer_id
$$;

-- The service of a layer and its id there, which clients see. The catalog tables hold only the stored id.
CREATE FUNCTION pg_temp.published_layer(target_layer_id integer) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT jsonb_build_object('service', member.service_name, 'id', (publication ->> 'layerIndex')::integer)
    FROM honua.metadata_v2_current
    JOIN honua.metadata_v2_snapshots AS snapshot USING (environment, revision)
    CROSS JOIN LATERAL jsonb_array_elements(snapshot.document -> 'publications') AS publication
    JOIN honua.service_layers AS member ON member.layer_id = target_layer_id
    WHERE snapshot.document #>> '{metadata,id}' = 'ci-compatibility-seed'
      AND publication ->> 'storageBindingId' = 'storage-layer-' || target_layer_id
      AND publication ->> 'serviceId' = 'svc-' || replace(member.service_name, '_', '-') || '-feature'
$$;

-- The query with its filters on category, place and time, its order and its answer on one layer.
CREATE FUNCTION pg_temp.combined_query(target_layer_id integer, query jsonb) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT query || jsonb_build_object(
        'where', 'category = ''group-3''',
        'orderBy', 'amount ascending, then objectid descending',
        'count', count(*),
        'orderedIdsSha256', pg_temp.ordered_ids_sha256(
            array_agg(objectid ORDER BY (attributes ->> 'amount')::bigint, objectid DESC)))
    FROM honua.features
    WHERE layer_id = target_layer_id
      AND attributes ->> 'category' = 'group-3'
      AND ST_Intersects(geometry, ST_MakeEnvelope(
          (query #>> '{bbox,0}')::double precision, (query #>> '{bbox,1}')::double precision,
          (query #>> '{bbox,2}')::double precision, (query #>> '{bbox,3}')::double precision, 4326))
      AND (attributes ->> 'observed_at')::timestamptz
          BETWEEN (query ->> 'timeFrom')::timestamptz AND (query ->> 'timeTo')::timestamptz
$$;

CREATE TEMPORARY VIEW points AS
SELECT
    objectid, geometry,
    attributes ->> 'category' AS category,
    (attributes ->> 'rank')::integer AS rank,
    (attributes ->> 'enabled')::boolean AS enabled,
    attributes ->> 'condition' AS condition,
    (attributes ->> 'amount')::bigint AS amount,
    (attributes ->> 'big_value')::bigint AS big_value,
    (attributes ->> 'observed_at')::timestamptz AS observed_at
FROM honua.features
WHERE layer_id = 72001;

-- A regular polygon with 1,200 distinct vertices; rounding makes the client's copy exact.
CREATE TEMPORARY TABLE large_polygon AS
SELECT ST_SetSRID(ST_MakePolygon(ST_MakeLine(vertex ORDER BY step)), 4326) AS shape
FROM (
    SELECT step, ST_MakePoint(
        round((-158.0005 + 0.15 * cosd(0.3 * (step % 1200)))::numeric, 7)::double precision,
        round((21.4005 + 0.12 * sind(0.3 * (step % 1200)))::numeric, 7)::double precision) AS vertex
    FROM generate_series(0, 1200) AS step) AS ring;

CREATE TEMPORARY VIEW answer_key AS
SELECT jsonb_build_object(
    'keyVersion', 1,
    'service', jsonb_build_object(
        'name', 'sdk_conformance',
        'layerCount', (SELECT count(*) FROM honua.service_layers WHERE service_name = 'sdk_conformance'),
        'layers', (
            SELECT jsonb_agg(jsonb_build_object('id', layer.layer_id, 'name', layer.layer_name) ORDER BY layer.layer_id)
            FROM honua.service_layers AS member
            JOIN honua.layers AS layer USING (layer_id)
            WHERE member.service_name = 'sdk_conformance')),
    'layers', jsonb_build_object(
        'points_50k', pg_temp.layer_totals(72001) || (
            SELECT jsonb_build_object(
                'firstId', min(objectid),
                'lastId', max(objectid),
                'amountSum', sum(amount),
                'bigValueMax', max(big_value)::text,
                'nullConditionCount', count(*) FILTER (WHERE condition IS NULL),
                'enabledCount', count(*) FILTER (WHERE enabled),
                'rank3Count', count(*) FILTER (WHERE rank = 3),
                'groupCount', count(DISTINCT category)) FROM points) || jsonb_build_object(
            'groups', (
                SELECT jsonb_agg(jsonb_build_object(
                    'category', category, 'count', group_count, 'amountSum', amount_sum) ORDER BY category)
                FROM (
                    SELECT category, count(*) AS group_count, sum(amount) AS amount_sum
                    FROM points GROUP BY category) AS grouped)),
        'points_100k', pg_temp.layer_totals(72002) || (
            SELECT jsonb_build_object(
                'firstId', min(objectid),
                'lastId', max(objectid),
                'first1000IdsSha256', pg_temp.ids_sha256((array_agg(objectid ORDER BY objectid))[1:1000]),
                'amountSum', sum((attributes ->> 'amount')::bigint))
            FROM honua.features WHERE layer_id = 72002),
        'edge', pg_temp.layer_totals(72003) || (
            SELECT jsonb_build_object(
                'firstId', min(objectid)::text,
                'lastId', max(objectid)::text,
                'maxInt64', max((attributes ->> 'big_value')::bigint)::text,
                'maxInt64RowId', (array_agg(objectid ORDER BY (attributes ->> 'big_value')::bigint DESC))[1]::text,
                'bigValuesSha256', pg_temp.ids_sha256(array_agg((attributes ->> 'big_value')::bigint)),
                'amountSum', sum((attributes ->> 'amount')::numeric)::text,
                'amountsSha256', encode(sha256(convert_to(string_agg(trim_scale((attributes ->> 'amount')::numeric)::text, ',' ORDER BY objectid), 'UTF8')), 'hex'),
                'nullGeometryCount', count(*) FILTER (WHERE geometry IS NULL),
                'nullNoteCount', count(*) FILTER (WHERE attributes ->> 'note' IS NULL),
                'emptyNoteCount', count(*) FILTER (WHERE attributes ->> 'note' = ''),
                'partCount', sum(ST_NumGeometries(geometry)),
                'holeCount', sum((SELECT sum(ST_NumInteriorRings(part.geom)) FROM ST_Dump(geometry) AS part)),
                'areaSquareDegrees', round(sum(ST_Area(geometry))::numeric, 9))
            FROM honua.features WHERE layer_id = 72003) || jsonb_build_object(
            'columns', (
                SELECT jsonb_agg(field_name ORDER BY field_name COLLATE "C")
                FROM honua.layer_fields WHERE layer_id = 72003 AND field_type <> 'Geometry')),
        'zones_utm', pg_temp.layer_totals(72004) || jsonb_build_object(
            'storedSrid', (SELECT min(ST_SRID(geometry)) FROM honua.features WHERE layer_id = 72004),
            'samples', (
                SELECT jsonb_agg(jsonb_build_object(
                    'id', objectid,
                    'epsg4326', pg_temp.vertices(geometry, 4326, 9),
                    'epsg3857', pg_temp.vertices(geometry, 3857, 4),
                    'epsg26904', pg_temp.vertices(geometry, 26904, 4)) ORDER BY objectid)
                FROM honua.features WHERE objectid IN (724000001, 724000250, 724000500))),
        'zones_north_first', pg_temp.layer_totals(72009) || jsonb_build_object(
            'samples', (
                SELECT jsonb_agg(jsonb_build_object(
                    'id', objectid,
                    'epsg3851', pg_temp.vertices(geometry, 3851, 4)) ORDER BY objectid)
                FROM honua.features WHERE layer_id = 72009)),
        'points_900', pg_temp.layer_totals(72008),
        'crossed_first', pg_temp.layer_totals(72010) || pg_temp.published_layer(72010),
        'crossed_second', pg_temp.layer_totals(72011) || pg_temp.published_layer(72011),
        'process_points', (
            SELECT jsonb_build_object('count', count(*), 'idsSha256', pg_temp.ids_sha256(array_agg(objectid)))
            FROM honua.features WHERE layer_id = 72021 AND attributes ->> 'visibility' = 'public') || pg_temp.published_layer(72021),
        'process_zones', pg_temp.layer_totals(72022) || pg_temp.published_layer(72022),
        'process_empty', pg_temp.layer_totals(72023) || pg_temp.published_layer(72023),
        'points_filtered', (
            SELECT jsonb_build_object(
                'count', count(*) FILTER (WHERE visible),
                'idsSha256', pg_temp.ids_sha256(array_agg(objectid) FILTER (WHERE visible)),
                'amountSum', sum(amount) FILTER (WHERE visible),
                'storedCount', count(*),
                'hiddenSampleId', min(objectid) FILTER (WHERE NOT visible))
            FROM (
                SELECT objectid, attributes ->> 'visibility' = 'public' AS visible, (attributes ->> 'amount')::bigint AS amount
                FROM honua.features WHERE layer_id = 72005) AS filtered),
        'editable', pg_temp.layer_totals(72006) || (
            SELECT jsonb_build_object(
                'closedCount', count(*) FILTER (WHERE attributes ->> 'status' = 'closed'),
                'openCount', count(*) FILTER (WHERE attributes ->> 'status' = 'open'),
                'openIdsSha256', pg_temp.ids_sha256(array_agg(objectid) FILTER (WHERE attributes ->> 'status' = 'open')),
                'firstRow', (array_agg(jsonb_build_object('id', objectid) || attributes ORDER BY objectid))[1])
            FROM honua.features WHERE layer_id = 72006),
        'replica', pg_temp.layer_totals(72007) || (
            SELECT jsonb_build_object(
                'amountSum', sum((attributes ->> 'amount')::bigint),
                'firstRow', (array_agg(jsonb_build_object('id', objectid) || attributes ORDER BY objectid))[1])
            FROM honua.features WHERE layer_id = 72007)),
    'queries', jsonb_build_object(
        'largeAmounts', (
            SELECT jsonb_build_object(
                'where', 'amount >= 50',
                'count', count(*),
                'idsSha256', pg_temp.ids_sha256(array_agg(objectid)),
                'selectedIds', (SELECT jsonb_agg(id ORDER BY id) FROM generate_series(725000001, 725000020) AS id),
                'matchingIds', jsonb_agg(objectid ORDER BY objectid) FILTER (WHERE objectid BETWEEN 725000001 AND 725000020))
            FROM honua.features
            WHERE layer_id = 72005 AND attributes ->> 'visibility' = 'public' AND (attributes ->> 'amount')::bigint >= 50),
        'largeThinAmounts', (
            SELECT jsonb_build_object(
                'where', 'amount >= 900', 'count', count(*), 'idsSha256', pg_temp.ids_sha256(array_agg(objectid)))
            FROM honua.features WHERE layer_id = 72002 AND (attributes ->> 'amount')::bigint >= 900),
        'offset10Limit5', jsonb_build_object('ids', (
            SELECT jsonb_agg(objectid ORDER BY objectid)
            FROM (SELECT objectid FROM points ORDER BY objectid OFFSET 10 LIMIT 5) AS page)),
        'group3', (
            SELECT jsonb_build_object(
                'where', 'category = ''group-3''',
                'count', count(*), 'amountSum', sum(amount), 'idsSha256', pg_temp.ids_sha256(array_agg(objectid)))
            FROM points WHERE category = 'group-3'),
        'group3Selection', (
            SELECT jsonb_build_object(
                'selectedIds', jsonb_agg(objectid ORDER BY objectid),
                'matchingIds', jsonb_agg(objectid ORDER BY objectid) FILTER (WHERE category = 'group-3'))
            FROM points WHERE objectid BETWEEN 721000001 AND 721000020),
        'group3InView', (
            SELECT jsonb_build_object(
                'bbox', '[-158.1005, 21.2505, -157.8505, 21.5005]'::jsonb,
                'count', count(*), 'idsSha256', pg_temp.ids_sha256(array_agg(objectid)))
            FROM points
            WHERE category = 'group-3'
              AND ST_Intersects(geometry, ST_MakeEnvelope(-158.1005, 21.2505, -157.8505, 21.5005, 4326))),
        'everyTenthId', (
            SELECT jsonb_build_object(
                'firstId', 721000010, 'step', 10, 'inputCount', 5000,
                'count', count(*), 'idsSha256', pg_temp.ids_sha256(array_agg(objectid)))
            FROM points
            WHERE objectid IN (SELECT 721000000 + 10 * k FROM generate_series(1, 5000) AS k)),
        'polygon1200', (
            SELECT jsonb_build_object(
                'geometry', (SELECT ST_AsGeoJSON(shape, 7)::jsonb FROM large_polygon),
                'vertexCount', (SELECT ST_NPoints(shape) - 1 FROM large_polygon),
                'count', count(*), 'idsSha256', pg_temp.ids_sha256(array_agg(objectid)))
            FROM points WHERE ST_Intersects(geometry, (SELECT shape FROM large_polygon))),
        'combined', pg_temp.combined_query(72001, '{
            "bbox": [-158.1005, 21.2505, -157.8505, 21.5005],
            "timeFrom": "2026-02-01T00:00:00Z",
            "timeTo": "2026-08-01T00:00:00Z"}'),
        'combinedInFile', pg_temp.combined_query(72008, '{
            "bbox": [-158.2705, 21.2905, -157.8305, 21.7305],
            "timeFrom": "2026-02-01T00:00:00Z",
            "timeTo": "2026-08-02T00:00:00Z"}'),
        'windows64', (
            SELECT jsonb_build_object(
                'windowSize', 100,
                'windowCount', count(*),
                'evenWindowsIdsSha256', jsonb_agg(window_sha256 ORDER BY window_index) FILTER (WHERE window_index % 2 = 0))
            FROM (
                SELECT (objectid - 721000001) / 100 AS window_index, pg_temp.ids_sha256(array_agg(objectid)) AS window_sha256
                FROM points WHERE objectid <= 721006400
                GROUP BY 1) AS windows))
) AS document;
