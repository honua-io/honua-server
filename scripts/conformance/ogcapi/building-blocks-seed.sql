-- What the building-block gate needs beside the shared Features seed: a second layer to join with, and H3.

BEGIN;

CREATE EXTENSION IF NOT EXISTS h3_postgis CASCADE;

WITH layer AS (
    INSERT INTO honua.layers (
        layer_name, description, table_schema, table_name, geometry_type, srid, extent, default_visibility, metadata
    )
    VALUES (
        'Join Areas',
        'Areas to join the seeded points with',
        'honua',
        'features',
        'Polygon',
        4326,
        ST_MakeEnvelope(-123, 37, -122, 38, 4326),
        TRUE,
        '{"accessPolicy":{"allowAnonymous":true}}'::jsonb
    )
    RETURNING layer_id
), area AS (
    INSERT INTO honua.features (layer_id, geometry, attributes)
    SELECT layer_id, ST_MakeEnvelope(-123, 37, -122, 38, 4326), jsonb_build_object('name', 'Bay Area')
    FROM layer
)
INSERT INTO honua.layer_fields (layer_id, field_name, field_type, field_order, max_length, nullable, description)
SELECT layer.layer_id, fields.*
FROM layer
CROSS JOIN (VALUES
    ('objectid', 'Integer', 0, NULL::integer, FALSE, 'Object ID'),
    ('name', 'String', 1, 255, TRUE, 'Display name'),
    ('shape', 'Geometry', 2, NULL::integer, TRUE, 'Area geometry')
) AS fields(field_name, field_type, field_order, max_length, nullable, description);

COMMIT;
