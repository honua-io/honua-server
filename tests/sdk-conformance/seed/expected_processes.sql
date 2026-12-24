-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- The inputs and the answers of the geoprocessing scenarios, one member per process and one below it per
-- input. Runs after expected.sql, whose functions it uses. The order of the rows changes the last digits of a sum
-- of areas, so every such sum has one.

CREATE TEMPORARY TABLE process_rows AS
SELECT layer_id, objectid, geometry, attributes, (attributes ->> 'amount')::bigint AS amount
FROM honua.features
WHERE layer_id IN (72010, 72021, 72022, 72023)
  AND COALESCE(attributes ->> 'visibility', 'public') = 'public';

-- The limit is a filter on the amount, which the layer lets through only for the rows it shows.
CREATE TEMPORARY TABLE process_inputs AS
SELECT input, layer_id, amount_limit, selected_ids,
    pg_temp.published_layer(layer_id) || jsonb_strip_nulls(jsonb_build_object(
        'where', 'amount >= ' || amount_limit, 'selectedIds', to_jsonb(selected_ids))) AS description
FROM (VALUES
    ('crossed',    72010, NULL, NULL),
    ('projected',  72022, NULL, NULL),
    ('filtered',   72021, NULL, NULL),
    ('twoFilters', 72021, 50,   NULL),
    ('selection',  72021, 50,   (SELECT array_agg(id) FROM generate_series(720210001, 720210030) AS id)),
    ('noMatch',    72021, 1000, NULL),
    ('emptyLayer', 72023, NULL, NULL)
) AS listed(input, layer_id, amount_limit, selected_ids);

CREATE TEMPORARY VIEW process_input_rows AS
SELECT given.input, stored.*
FROM process_inputs AS given
JOIN process_rows AS stored USING (layer_id)
WHERE (given.amount_limit IS NULL OR stored.amount >= given.amount_limit)
  AND (given.selected_ids IS NULL OR stored.objectid = ANY(given.selected_ids));

CREATE FUNCTION pg_temp.input_totals(target_input text) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT jsonb_build_object('count', count(*), 'idsSha256', pg_temp.ids_sha256(array_agg(objectid)))
    FROM process_input_rows WHERE input = target_input
$$;

-- The input layer keeps its coordinate system, and a distance in metres holds in either kind of system.
CREATE FUNCTION pg_temp.buffered_area(shape geometry, metres double precision) RETURNS double precision
LANGUAGE sql STABLE AS $$
    SELECT ST_Area(CASE ST_SRID(shape)
        WHEN 4326 THEN ST_Buffer(shape::geography, metres)::geometry
        ELSE ST_Buffer(shape, metres) END)
$$;

CREATE FUNCTION pg_temp.dissolved(target_input text, group_field text, sum_field text) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT jsonb_build_object(
        'groups', COALESCE(jsonb_agg(jsonb_build_object('group', group_name, 'count', group_count, 'sum', group_sum) ORDER BY group_name), '[]'),
        'areaSum', COALESCE(sum(area ORDER BY group_name), 0))
    FROM (
        SELECT attributes ->> group_field AS group_name, count(*) AS group_count,
            sum(CASE sum_field WHEN 'objectid' THEN objectid ELSE (attributes ->> sum_field)::bigint END) AS group_sum,
            ST_Area(ST_Union(geometry ORDER BY objectid)) AS area
        FROM process_input_rows WHERE input = target_input
        GROUP BY 1) AS grouped
$$;

CREATE FUNCTION pg_temp.projected_vertices(shape geometry, target_srid integer, digits integer) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT CASE GeometryType(shape)
        WHEN 'POINT' THEN jsonb_build_array(jsonb_build_array(
            round(ST_X(ST_Transform(shape, target_srid))::numeric, digits),
            round(ST_Y(ST_Transform(shape, target_srid))::numeric, digits)))
        ELSE pg_temp.vertices(shape, target_srid, digits) END
$$;

CREATE FUNCTION pg_temp.projected_sample(target_input text, target_srid integer, digits integer) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT pg_temp.projected_vertices(geometry, target_srid, digits)
    FROM process_input_rows WHERE input = target_input
    ORDER BY objectid LIMIT 1
$$;

-- Both layers meet in the system of the target, as the process does it.
CREATE FUNCTION pg_temp.joined(target_input text, join_layer_id integer, carried_field text, least_weight integer) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT pg_temp.input_totals(target_input) || jsonb_build_object(
        'matchCount', count(*),
        'carried', COALESCE(jsonb_agg(entry ORDER BY entry COLLATE "C"), '[]'))
    FROM (
        SELECT target.objectid || ' ' || (reference.attributes ->> carried_field) AS entry
        FROM process_input_rows AS target
        JOIN process_rows AS reference
            ON reference.layer_id = join_layer_id
            AND ST_Intersects(target.geometry, ST_Transform(reference.geometry, ST_SRID(target.geometry)))
            AND (least_weight IS NULL OR (reference.attributes ->> 'weight')::integer >= least_weight)
        WHERE target.input = target_input) AS matches
$$;

CREATE FUNCTION pg_temp.copied(target_input text) RETURNS jsonb
LANGUAGE sql STABLE AS $$
    SELECT jsonb_build_object(
        'count', count(*),
        'namesSha256', encode(sha256(convert_to(COALESCE(
            string_agg(attributes ->> 'name', ',' ORDER BY attributes ->> 'name' COLLATE "C"), ''), 'UTF8')), 'hex'),
        'sampleVertices', COALESCE((array_agg(
            pg_temp.projected_vertices(geometry, 4326, 9) ORDER BY attributes ->> 'name' COLLATE "C"))[1], '[]'))
    FROM process_input_rows WHERE input = target_input
$$;

CREATE TEMPORARY VIEW process_answers AS
SELECT jsonb_object_agg(process, inputs) AS document
FROM (
    SELECT process, jsonb_object_agg(input, given.description || parameters || answer) AS inputs
    FROM (
        SELECT 'buffer' AS process, input, jsonb_build_object('distanceMetres', 100) AS parameters,
            pg_temp.input_totals(input) || jsonb_build_object('areaSum', (
                SELECT COALESCE(sum(pg_temp.buffered_area(geometry, 100) ORDER BY objectid), 0)
                FROM process_input_rows AS stored WHERE stored.input = listed.input)) AS answer
        FROM unnest(ARRAY['crossed', 'projected', 'twoFilters', 'selection', 'noMatch']) AS listed(input)
        UNION ALL
        SELECT 'dissolve', input, jsonb_strip_nulls(jsonb_build_object('groupBy', group_field, 'sumField', sum_field)),
            pg_temp.dissolved(input, group_field, sum_field)
        FROM (VALUES
            ('crossed',    NULL,       'objectid'),
            ('projected',  'district', 'weight'),
            ('twoFilters', 'kind',     'amount'),
            ('selection',  'kind',     'amount'),
            ('noMatch',    'kind',     'amount')) AS listed(input, group_field, sum_field)
        UNION ALL
        SELECT 'simplify', input, jsonb_build_object('tolerance', tolerance),
            pg_temp.input_totals(input) || jsonb_build_object('vertexCount', (
                SELECT COALESCE(sum(CASE GeometryType(geometry) WHEN 'POINT' THEN 1
                    ELSE ST_NPoints(ST_SimplifyPreserveTopology(geometry, tolerance)) - 1 END), 0)
                FROM process_input_rows AS stored WHERE stored.input = listed.input), 'areaSum', (
                SELECT COALESCE(sum(ST_Area(ST_SimplifyPreserveTopology(geometry, tolerance)) ORDER BY objectid), 0)
                FROM process_input_rows AS stored WHERE stored.input = listed.input))
        FROM (VALUES
            ('crossed', 0.0001), ('projected', 5), ('twoFilters', 0.0001), ('selection', 0.0001), ('noMatch', 0.0001)
        ) AS listed(input, tolerance)
        UNION ALL
        SELECT 'project', input, jsonb_build_object('targetSrid', target_srid),
            pg_temp.input_totals(input) || jsonb_build_object(
                'sampleVertices', COALESCE(pg_temp.projected_sample(input, target_srid, digits), '[]'))
        FROM (VALUES ('crossed', 3857, 4), ('projected', 4326, 9), ('filtered', 26904, 4), ('emptyLayer', 3857, 4)
        ) AS listed(input, target_srid, digits)
        UNION ALL
        SELECT 'spatialJoin', input, jsonb_strip_nulls(jsonb_build_object(
                'joinLayer', pg_temp.published_layer(join_layer_id), 'carriedField', carried_field,
                'joinWhere', 'weight >= ' || least_weight)),
            pg_temp.joined(input, join_layer_id, carried_field, least_weight)
        FROM (VALUES
            ('crossed',    72022, 'zone_code', NULL),
            ('projected',  72010, 'name',      NULL),
            ('twoFilters', 72022, 'zone_code', 20),
            ('selection',  72022, 'zone_code', NULL),
            ('noMatch',    72022, 'zone_code', NULL)) AS listed(input, join_layer_id, carried_field, least_weight)
        UNION ALL
        SELECT 'enrich', input, jsonb_build_object('datasetId', 'conformance-zones', 'outputField', 'zone_code'),
            pg_temp.joined(input, 72022, 'zone_code', NULL)
        FROM unnest(ARRAY['crossed', 'twoFilters', 'noMatch']) AS listed(input)
        UNION ALL
        SELECT 'copy', input, '{}'::jsonb, pg_temp.copied(input)
        FROM unnest(ARRAY['crossed', 'projected', 'twoFilters', 'selection', 'noMatch']) AS listed(input)
    ) AS listed_answer
    JOIN process_inputs AS given USING (input)
    GROUP BY process) AS by_process;
