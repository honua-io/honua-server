-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Service, layer and field rows of the conformance dataset. Every layer stores its rows in
-- honua.features. The service opts in to anonymous reads and writes so that a client without
-- credentials can run every scenario that does not test credentials.

DELETE FROM honua.service_layers WHERE service_name IN ('sdk_conformance', 'sdk_conformance_crossed', 'sdk_conformance_processes');
DELETE FROM honua.layers WHERE layer_id BETWEEN 72001 AND 72023;

INSERT INTO honua.services (
    service_name, description, srid, supported_formats, capabilities, service_extent, metadata)
SELECT
    service_name, description, 4326, ARRAY['JSON', 'GeoJSON'], capabilities,
    ST_MakeEnvelope(-159.0, 18.0, -153.0, 23.0, 4326),
    '{"accessPolicy": {"allowAnonymous": true, "allowAnonymousWrite": true}}'::jsonb
FROM (VALUES
    ('sdk_conformance', 'Deterministic dataset for the cross-SDK conformance scenarios',
        ARRAY['Query', 'Extract', 'Create', 'Update', 'Delete', 'Sync']),
    ('sdk_conformance_crossed', 'Two layers that each have the stored id of the other as their number',
        ARRAY['Query', 'Extract']),
    ('sdk_conformance_processes', 'Layers numbered by their position, for the geoprocessing scenarios',
        ARRAY['Query', 'Extract'])
) AS service(service_name, description, capabilities)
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
    geometry_column, storage_options, storage_srid, temporal_column, geometry_type, srid,
    extent, default_visibility, enabled, metadata)
SELECT
    layer_id, layer_name, description, 'honua', 'features', 'objectid',
    'geometry', '{"attributesColumn": "attributes"}'::jsonb, srid, temporal_column, geometry_type, srid,
    CASE srid WHEN 3851 THEN ST_MakeEnvelope(171.0, -41.0, 174.0, -39.0, 4326)
        ELSE ST_MakeEnvelope(-159.0, 18.0, -153.0, 23.0, 4326) END, true, true,
    jsonb_build_object('accessPolicy', jsonb_build_object('allowAnonymous', true, 'allowAnonymousWrite', true))
        || CASE WHEN temporal_column IS NULL THEN '{}'::jsonb
                ELSE jsonb_build_object('timeInfo', jsonb_build_object('startTimeField', temporal_column)) END
FROM (VALUES
    (72001, 'points_50k',      'Points spanning many pages, with groups, nulls and 64-bit values', 'Point', 4326, 'observed_at'),
    (72002, 'points_100k',     'Thin points spanning more than one hundred pages',                 'Point', 4326, NULL),
    (72003, 'edge',            'Large ids, null geometry, multipart shapes, decimals and JSON',    'MultiPolygon', 4326, NULL),
    (72004, 'zones_utm',       'Square zones stored in a projected coordinate system',             'Polygon', 26904, NULL),
    (72005, 'points_filtered', 'Points behind a permanent layer filter',                           'Point', 4326, NULL),
    (72006, 'editable',        'Editable points with attachments',                                 'Point', 4326, NULL),
    (72007, 'replica',         'Points available for offline synchronization',                     'Point', 4326, NULL),
    (72008, 'points_900',      'Points that fit in one exported file',                             'Point', 4326, 'observed_at'),
    (72009, 'zones_north_first', 'Square zones stored in a system whose first axis is northing',    'Polygon', 3851, NULL),
    (72010, 'crossed_first',   'Points of a layer whose number is the stored id of crossed_second', 'Point', 4326, NULL),
    (72011, 'crossed_second',  'Points of a layer whose number is the stored id of crossed_first', 'Point', 4326, NULL),
    (72021, 'process_points',  'Points behind a permanent layer filter, some inside the zones',    'Point', 4326, NULL),
    (72022, 'process_zones',   'Overlapping zones with surplus vertices, stored in a projected system', 'Polygon', 26904, NULL),
    (72023, 'process_empty',   'A layer without rows',                                             'Point', 4326, NULL)
) AS layer(layer_id, layer_name, description, geometry_type, srid, temporal_column);

INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
SELECT service_name, layer_id, layer_id - first_layer_id
FROM (VALUES
    ('sdk_conformance', 72001, 72009),
    ('sdk_conformance_crossed', 72010, 72011),
    ('sdk_conformance_processes', 72021, 72023)
) AS member(service_name, first_layer_id, last_layer_id)
JOIN honua.layers ON layer_id BETWEEN first_layer_id AND last_layer_id;

INSERT INTO honua.layer_fields (layer_id, field_name, field_type, field_order, max_length, nullable, description)
SELECT
    layer_id, field_name, field_type,
    row_number() OVER (PARTITION BY layer_id ORDER BY position) - 1,
    max_length, nullable, description
FROM (VALUES
    ( 1, 72001, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72001, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72001, 'category',      'String',   32,   false, 'One of seven groups'),
    ( 4, 72001, 'rank',          'Integer',  NULL, false, 'Numeric group from 1 to 7'),
    ( 5, 72001, 'enabled',       'Boolean',  NULL, false, 'True on every third row'),
    ( 6, 72001, 'condition',     'String',   32,   true,  'Null on every tenth row'),
    ( 7, 72001, 'amount',        'Integer',  NULL, false, 'Whole number used for sums'),
    ( 8, 72001, 'big_value',     'Long',     NULL, false, 'Unique whole number above two to the power 53'),
    ( 9, 72001, 'observed_at',   'DateTime', NULL, false, 'Observation time'),
    (10, 72001, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72002, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72002, 'amount',        'Integer',  NULL, false, 'Whole number used for sums'),
    ( 3, 72002, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72003, 'objectid',      'Long',     NULL, false, 'Object id above two to the power 53'),
    ( 2, 72003, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72003, 'big_value',     'Long',     NULL, false, 'Unique whole number ending at the largest 64-bit value'),
    ( 4, 72003, 'amount',        'Double',   NULL, false, 'Decimal number'),
    ( 5, 72003, 'note',          'String',   64,   true,  'Null, empty or text'),
    ( 6, 72003, 'document',      'Json',     NULL, true,  'Nested JSON value'),
    ( 7, 72003, 'access_token',  'String',   64,   true,  'Ordinary text column with a sensitive-looking name'),
    ( 8, 72003, 'password_hint', 'String',   64,   true,  'Ordinary text column with a sensitive-looking name'),
    ( 9, 72003, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72004, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72004, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72004, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72005, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72005, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72005, 'visibility',    'String',   32,   false, 'The permanent layer filter keeps the value public'),
    ( 4, 72005, 'amount',        'Integer',  NULL, false, 'Whole number used for sums'),
    ( 5, 72005, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72006, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72006, 'globalid',      'Uuid',     NULL, false, 'Stable client id'),
    ( 3, 72006, 'name',          'String',   64,   false, 'Name'),
    ( 4, 72006, 'status',        'String',   32,   false, 'open or closed'),
    ( 5, 72006, 'priority',      'Integer',  NULL, false, 'Priority'),
    ( 6, 72006, 'amount',        'Double',   NULL, false, 'Decimal number'),
    ( 7, 72006, 'details',       'Json',     NULL, true,  'Nested JSON value'),
    ( 8, 72006, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72007, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72007, 'globalid',      'Uuid',     NULL, false, 'Stable client id'),
    ( 3, 72007, 'name',          'String',   64,   false, 'Name'),
    ( 4, 72007, 'status',        'String',   32,   false, 'Text value changed by edits'),
    ( 5, 72007, 'amount',        'Integer',  NULL, false, 'Whole number used for sums'),
    ( 6, 72007, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72008, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72008, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72008, 'category',      'String',   32,   false, 'One of seven groups'),
    ( 4, 72008, 'amount',        'Integer',  NULL, false, 'Whole number that several rows share'),
    ( 5, 72008, 'observed_at',   'DateTime', NULL, false, 'Observation time'),
    ( 6, 72008, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72009, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72009, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72009, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72010, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72010, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72010, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72011, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72011, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72011, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72021, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72021, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72021, 'kind',          'String',   32,   false, 'One of three groups'),
    ( 4, 72021, 'visibility',    'String',   32,   false, 'The permanent layer filter keeps the value public'),
    ( 5, 72021, 'amount',        'Integer',  NULL, false, 'Whole number used for sums'),
    ( 6, 72021, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72022, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72022, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72022, 'district',      'String',   32,   false, 'One of three groups of zones that overlap'),
    ( 4, 72022, 'zone_code',     'String',   32,   false, 'Unique code that a join carries'),
    ( 5, 72022, 'weight',        'Integer',  NULL, false, 'Whole number used for sums'),
    ( 6, 72022, 'shape',         'Geometry', NULL, true,  'Geometry'),
    ( 1, 72023, 'objectid',      'Integer',  NULL, false, 'Object id'),
    ( 2, 72023, 'name',          'String',   64,   false, 'Name'),
    ( 3, 72023, 'shape',         'Geometry', NULL, true,  'Geometry')
) AS field(position, layer_id, field_name, field_type, max_length, nullable, description);

INSERT INTO honua.enrichment_datasets (id, title, layer_id, geometry_type, join_attributes, minimum_edition)
VALUES ('conformance-zones', 'Zones for the geoprocessing scenarios', 72022, 'Polygon', 'zone_code', 'Community')
ON CONFLICT (id) DO UPDATE SET layer_id = excluded.layer_id, join_attributes = excluded.join_attributes;
