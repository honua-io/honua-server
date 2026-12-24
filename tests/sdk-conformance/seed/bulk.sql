-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Rows of the read-only layers. The setting below is the change trigger's own switch for bulk
-- loads: these rows write no change-log entries. The last statement turns it off again, so later
-- statements of the same transaction are logged.

SET LOCAL honua.snapshot_load = 'on';

DELETE FROM honua.features WHERE layer_id BETWEEN 72001 AND 72005 OR layer_id BETWEEN 72008 AND 72023;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    721000000 + n,
    72001,
    ST_SetSRID(ST_MakePoint(-158.3 + 0.002 * ((n - 1) % 335), 21.2 + 0.003 * ((n - 1) / 335)), 4326),
    jsonb_build_object(
        'name', 'point ' || n,
        'category', 'group-' || (1 + n % 7),
        'rank', 1 + n % 7,
        'enabled', n % 3 = 0,
        'condition', CASE n % 10 WHEN 0 THEN NULL WHEN 1 THEN 'poor' ELSE 'good' END,
        'amount', (n::bigint * 7919) % 1000,
        'big_value', 9007199254740993 + 2 * n::bigint,
        'observed_at', to_char(TIMESTAMP '2026-01-01' + n * INTERVAL '10 minutes', 'YYYY-MM-DD"T"HH24:MI:SS"Z"'))
FROM generate_series(1, 50250) AS n;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    722000000 + n,
    72002,
    ST_SetSRID(ST_MakePoint(-158.3 + 0.002 * ((n - 1) % 335), 21.2 + 0.0015 * ((n - 1) / 335)), 4326),
    jsonb_build_object('amount', (n::bigint * 6361) % 1000)
FROM generate_series(1, 100500) AS n;

-- Geometry repeats every five rows: null, one part, two parts, one part with a hole, three parts
-- of which two have a hole.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    9007199254740993 + n,
    72003,
    CASE n % 5
        WHEN 0 THEN NULL
        ELSE (
            SELECT ST_Multi(ST_Collect(
                CASE WHEN (n % 5 = 3) OR (n % 5 = 4 AND part < 2)
                    THEN ST_Difference(
                        ST_MakeEnvelope(west, south, west + 0.03, south + 0.03, 4326),
                        ST_MakeEnvelope(west + 0.01, south + 0.01, west + 0.02, south + 0.02, 4326))
                    ELSE ST_MakeEnvelope(west, south, west + 0.03, south + 0.03, 4326)
                END ORDER BY part))
            FROM generate_series(0, CASE n % 5 WHEN 2 THEN 1 WHEN 4 THEN 2 ELSE 0 END) AS part
            CROSS JOIN LATERAL (
                SELECT -158.0 + 0.2 * (n % 20) + 0.05 * part AS west, 19.0 + 0.1 * (n / 20) AS south) AS corner)
    END,
    jsonb_build_object(
        'name', 'edge ' || n,
        'big_value', 9223372036854775807 - (250 - n),
        'amount', (n * 1234.5678 + 0.1)::numeric(12, 4),
        'note', CASE n % 3 WHEN 0 THEN NULL WHEN 1 THEN '' ELSE 'note ' || n END,
        'document', jsonb_build_object('index', n, 'tags', jsonb_build_array('a', 'b'), 'nested', jsonb_build_object('empty', '', 'none', NULL)),
        'access_token', 'ordinary text ' || n,
        'password_hint', 'ordinary hint ' || n)
FROM generate_series(1, 250) AS n;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    724000000 + n,
    72004,
    ST_MakeEnvelope(west, south, west + 500, south + 500, 26904),
    jsonb_build_object('name', 'zone ' || n)
FROM generate_series(1, 500) AS n
CROSS JOIN LATERAL (
    SELECT 600000 + 1000 * ((n - 1) % 25) AS west, 2350000 + 1000 * ((n - 1) / 25) AS south) AS corner;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    725000000 + n,
    72005,
    ST_SetSRID(ST_MakePoint(-157.9 + 0.01 * ((n - 1) % 40), 21.3 + 0.01 * ((n - 1) / 40)), 4326),
    jsonb_build_object(
        'name', 'filtered ' || n,
        'visibility', CASE WHEN n % 5 < 3 THEN 'public' ELSE 'hidden' END,
        'amount', (n * 17) % 100)
FROM generate_series(1, 1000) AS n;

-- The place of a row does not follow its time, so a filter on one never stands in for the other.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    728000000 + n,
    72008,
    ST_SetSRID(ST_MakePoint(-158.3 + 0.02 * (place % 30), 21.2 + 0.02 * (place / 30)), 4326),
    jsonb_build_object(
        'name', 'file point ' || n,
        'category', 'group-' || (1 + n % 7),
        'amount', (n * 7919) % 20,
        'observed_at', to_char(TIMESTAMP '2026-01-01' + n * INTERVAL '8 hours', 'YYYY-MM-DD"T"HH24:MI:SS"Z"'))
FROM generate_series(1, 900) AS n
CROSS JOIN LATERAL (SELECT (n * 71) % 900 AS place) AS cell;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    729000000 + n,
    72009,
    ST_MakeEnvelope(west, 7100000, west + 500, 7100500, 3851),
    jsonb_build_object('name', 'zone ' || n)
FROM generate_series(1, 3) AS n
CROSS JOIN LATERAL (SELECT 2900000 + 1000 * n AS west) AS corner;

-- The two layers share the places and names of their first rows, so only the ids and the counts tell them apart.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    layer_id * 10000 + n,
    layer_id,
    ST_SetSRID(ST_MakePoint(-157.9 + 0.01 * ((n - 1) % 10), 21.3 + 0.01 * ((n - 1) / 10)), 4326),
    jsonb_build_object('name', 'crossed ' || n)
FROM (VALUES (72010, 40), (72011, 60)) AS layer(layer_id, row_count)
CROSS JOIN LATERAL generate_series(1, row_count) AS n;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    720210000 + n,
    72021,
    ST_SetSRID(ST_MakePoint(-157.9 + 0.01 * ((n - 1) % 15), 21.3 + 0.01 * ((n - 1) / 15)), 4326),
    jsonb_build_object(
        'name', 'process point ' || n,
        'kind', 'kind-' || (1 + n % 3),
        'visibility', CASE WHEN n % 5 < 3 THEN 'public' ELSE 'hidden' END,
        'amount', (n * 17) % 100)
FROM generate_series(1, 150) AS n;

-- Neighbours in a row overlap by 500 metres. The middle of three sides stands out by one metre, which a simplification removes, and
-- that of the fourth by 50, which it keeps.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    720220000 + n,
    72022,
    ST_SetSRID(ST_MakePolygon(ST_MakeLine(ARRAY[
        ST_MakePoint(west, south), ST_MakePoint(west + 1500, south - 1), ST_MakePoint(west + 3000, south),
        ST_MakePoint(west + 3001, south + 1250), ST_MakePoint(west + 3000, south + 2500),
        ST_MakePoint(west + 1500, south + 2550), ST_MakePoint(west, south + 2500),
        ST_MakePoint(west - 1, south + 1250), ST_MakePoint(west, south)])), 26904),
    jsonb_build_object(
        'name', 'process zone ' || n, 'district', 'district-' || (1 + (n - 1) / 4), 'zone_code', 'Z' || lpad(n::text, 2, '0'), 'weight', n * 5)
FROM generate_series(1, 12) AS n
CROSS JOIN LATERAL (
    SELECT 613300 + 2500 * ((n - 1) % 4) AS west, 2355300 + 2700 * ((n - 1) / 4) AS south) AS corner;

SET LOCAL honua.snapshot_load TO DEFAULT;
