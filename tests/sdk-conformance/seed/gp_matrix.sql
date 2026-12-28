-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Dedicated seed for the layer-aware geoprocessing conformance matrix (sdk_conformance_gp).
-- Kept separate from sdk_conformance so existing R01-R20 / U01-U04 / W01-W10 service discovery
-- counts remain unchanged. Every layer intentionally assigns a non-monotonic service position
-- (layer_order) that differs from its stored layer_id.

SET LOCAL honua.snapshot_load = 'on';

DELETE FROM honua.features WHERE layer_id BETWEEN 72101 AND 72104;
DELETE FROM honua.service_layers WHERE service_name = 'sdk_conformance_gp';
DELETE FROM honua.layers WHERE layer_id BETWEEN 72101 AND 72104;

INSERT INTO honua.services (
    service_name, description, srid, supported_formats, capabilities, service_extent, metadata)
VALUES (
    'sdk_conformance_gp',
    'Deterministic unfriendly layers for the geoprocessing conformance matrix',
    4326,
    ARRAY['JSON', 'GeoJSON'],
    ARRAY['Query', 'Extract', 'Create', 'Update', 'Delete'],
    ST_MakeEnvelope(-159.0, 18.0, -153.0, 23.0, 4326),
    '{"accessPolicy": {"allowAnonymous": true, "allowAnonymousWrite": true}}'::jsonb)
ON CONFLICT (service_name) DO UPDATE SET
    description = EXCLUDED.description,
    srid = EXCLUDED.srid,
    supported_formats = EXCLUDED.supported_formats,
    capabilities = EXCLUDED.capabilities,
    service_extent = EXCLUDED.service_extent,
    metadata = EXCLUDED.metadata,
    updated_at = NOW();

INSERT INTO honua.layers (
    layer_id, layer_name, description, table_schema, table_name, primary_key_column,
    geometry_column, storage_options, storage_srid, geometry_type, srid,
    extent, default_visibility, enabled, metadata)
SELECT
    layer_id, layer_name, description, 'honua', 'features', 'objectid',
    'geometry', '{"attributesColumn": "attributes"}'::jsonb, srid, geometry_type, srid,
    CASE srid
        WHEN 3851 THEN ST_MakeEnvelope(171.0, -41.0, 174.0, -39.0, 4326)
        ELSE ST_MakeEnvelope(-159.0, 18.0, -153.0, 23.0, 4326)
    END,
    true, true,
    '{"accessPolicy": {"allowAnonymous": true, "allowAnonymousWrite": true}}'::jsonb
FROM (VALUES
    (72101, 'gp_points',            'Filtered points overlapping UTM zones',                  'Point',   4326),
    (72102, 'gp_zones_utm',         'Projected EPSG:26904 zones with carried fields',         'Polygon', 26904),
    (72103, 'gp_zones_north_first', 'Projected north-first EPSG:3851 polygons',               'Polygon', 3851),
    (72104, 'gp_editable',          'Editable points for copy, delete, and calculate-field',  'Point',   4326)
) AS layer(layer_id, layer_name, description, geometry_type, srid);

-- Deliberately non-monotonic service positions differing from stored layer_id values.
INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
VALUES
    ('sdk_conformance_gp', 72102, 0),
    ('sdk_conformance_gp', 72103, 1),
    ('sdk_conformance_gp', 72101, 2),
    ('sdk_conformance_gp', 72104, 5);

INSERT INTO honua.layer_fields (layer_id, field_name, field_type, field_order, max_length, nullable, description)
SELECT
    layer_id, field_name, field_type,
    row_number() OVER (PARTITION BY layer_id ORDER BY position) - 1,
    max_length, nullable, description
FROM (VALUES
    (1, 72101, 'objectid',   'Integer',  NULL, false, 'Object id'),
    (2, 72101, 'name',       'String',   64,   false, 'Name'),
    (3, 72101, 'category',   'String',   32,   false, 'Group name'),
    (4, 72101, 'visibility', 'String',   32,   false, 'Permanent filter keeps public'),
    (5, 72101, 'amount',     'Integer',  NULL, false, 'Numeric amount'),
    (6, 72101, 'status',     'String',   32,   false, 'open or closed'),
    (7, 72101, 'shape',      'Geometry', NULL, true,  'Point geometry'),
    (1, 72102, 'objectid',   'Integer',  NULL, false, 'Object id'),
    (2, 72102, 'zone_code',  'String',   16,   false, 'Zone code carried on join'),
    (3, 72102, 'zone_label', 'String',   64,   false, 'Zone label carried on join'),
    (4, 72102, 'active',     'Boolean',  NULL, false, 'Join filter flag'),
    (5, 72102, 'weight',     'Integer',  NULL, false, 'Zone weight'),
    (6, 72102, 'shape',      'Geometry', NULL, true,  'UTM polygon geometry'),
    (1, 72103, 'objectid',   'Integer',  NULL, false, 'Object id'),
    (2, 72103, 'name',       'String',   64,   false, 'Name'),
    (3, 72103, 'shape',      'Geometry', NULL, true,  'North-first polygon geometry'),
    (1, 72104, 'objectid',   'Integer',  NULL, false, 'Object id'),
    (2, 72104, 'name',       'String',   64,   false, 'Name'),
    (3, 72104, 'category',   'String',   32,   false, 'Group name'),
    (4, 72104, 'status',     'String',   32,   false, 'open or closed'),
    (5, 72104, 'amount',     'Integer',  NULL, false, 'Numeric amount'),
    (6, 72104, 'shape',      'Geometry', NULL, true,  'Point geometry')
) AS field(position, layer_id, field_name, field_type, max_length, nullable, description);

-- Six 1000x1000m zones in EPSG:26904; odd zones are active.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    721200000 + z,
    72102,
    ST_MakeEnvelope(600000 + 1000 * ((z - 1) % 3), 2350000 + 1000 * ((z - 1) / 3),
                    601000 + 1000 * ((z - 1) % 3), 2351000 + 1000 * ((z - 1) / 3), 26904),
    jsonb_build_object(
        'zone_code', 'Z' || z,
        'zone_label', 'Zone ' || z,
        'active', (z % 2 = 1),
        'weight', z * 10)
FROM generate_series(1, 6) AS z;

-- Sixty points constructed inside the six UTM zones and stored in EPSG:4326 so joins are exact.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    721100000 + n,
    72101,
    ST_Transform(ST_SetSRID(ST_MakePoint(
        600200 + 1000 * (((n - 1) / 10) % 3) + 60 * ((n - 1) % 10),
        2350200 + 1000 * (((n - 1) / 10) / 3) + 50 * ((n - 1) % 10)), 26904), 4326),
    jsonb_build_object(
        'name', 'gp point ' || n,
        'category', 'cat-' || (1 + (n % 3)),
        'visibility', CASE WHEN n % 5 < 3 THEN 'public' ELSE 'hidden' END,
        'amount', (n * 17) % 100,
        'status', CASE WHEN n % 2 = 0 THEN 'open' ELSE 'closed' END)
FROM generate_series(1, 60) AS n;

-- Four north-first EPSG:3851 polygons.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    721300000 + n,
    72103,
    ST_MakeEnvelope(2901000 + 1000 * n, 7100000, 2901500 + 1000 * n, 7100500, 3851),
    jsonb_build_object('name', 'nf zone ' || n)
FROM generate_series(1, 4) AS n;

-- Twenty editable points for copy, delete, and calculate-field matrix rows.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    721400000 + n,
    72104,
    ST_SetSRID(ST_MakePoint(-158.0 + 0.01 * n, 21.3 + 0.01 * (n % 5)), 4326),
    jsonb_build_object(
        'name', 'editable ' || n,
        'category', 'edit-' || (1 + (n % 2)),
        'status', CASE WHEN n % 2 = 0 THEN 'open' ELSE 'closed' END,
        'amount', n * 10)
FROM generate_series(1, 20) AS n;

SET LOCAL honua.snapshot_load TO DEFAULT;
