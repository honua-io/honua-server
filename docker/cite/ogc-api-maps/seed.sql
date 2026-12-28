-- Deterministic vector seed for OGC API - Maps 1.0 diagnostic CITE runs.
-- Populates three anonymous map-renderable collections (Points, Polygons, Lines)
-- matching test-run-props.xml (noofcollections=3).

BEGIN;

CREATE EXTENSION IF NOT EXISTS postgis;

TRUNCATE honua.layers RESTART IDENTITY CASCADE;
TRUNCATE honua.features RESTART IDENTITY;

WITH point_layer AS (
    INSERT INTO honua.layers (
        layer_name, description, table_schema, table_name,
        geometry_type, srid, extent, default_visibility, metadata
    )
    VALUES (
        'CITE Maps Points',
        'Seeded point features for OGC API Maps diagnostic conformance tests',
        'honua', 'features', 'Point', 4326,
        ST_MakeEnvelope(-180, -90, 180, 90, 4326),
        TRUE,
        '{"accessPolicy":{"allowAnonymous":true}}'::jsonb
    )
    RETURNING layer_id
)
INSERT INTO honua.features (layer_id, geometry, attributes)
SELECT layer_id, ST_SetSRID(ST_MakePoint(-122.4194, 37.7749), 4326),
       jsonb_build_object('name', 'San Francisco', 'category', 'city')
FROM point_layer
UNION ALL
SELECT layer_id, ST_SetSRID(ST_MakePoint(0.0, 51.5074), 4326),
       jsonb_build_object('name', 'London', 'category', 'city')
FROM point_layer
UNION ALL
SELECT layer_id, ST_SetSRID(ST_MakePoint(139.6917, 35.6895), 4326),
       jsonb_build_object('name', 'Tokyo', 'category', 'city')
FROM point_layer;

WITH polygon_layer AS (
    INSERT INTO honua.layers (
        layer_name, description, table_schema, table_name,
        geometry_type, srid, extent, default_visibility, metadata
    )
    VALUES (
        'CITE Maps Polygons',
        'Seeded polygon features for OGC API Maps diagnostic conformance tests',
        'honua', 'features', 'Polygon', 4326,
        ST_MakeEnvelope(-180, -90, 180, 90, 4326),
        TRUE,
        '{"accessPolicy":{"allowAnonymous":true}}'::jsonb
    )
    RETURNING layer_id
)
INSERT INTO honua.features (layer_id, geometry, attributes)
SELECT layer_id,
       ST_SetSRID(ST_MakePolygon(ST_GeomFromText('LINESTRING(-122.5 37.7, -122.3 37.7, -122.3 37.85, -122.5 37.85, -122.5 37.7)')), 4326),
       jsonb_build_object('name', 'Bay Area North', 'category', 'region')
FROM polygon_layer
UNION ALL
SELECT layer_id,
       ST_SetSRID(ST_MakePolygon(ST_GeomFromText('LINESTRING(-0.5 51.3, 0.3 51.3, 0.3 51.7, -0.5 51.7, -0.5 51.3)')), 4326),
       jsonb_build_object('name', 'Greater London', 'category', 'region')
FROM polygon_layer;

WITH line_layer AS (
    INSERT INTO honua.layers (
        layer_name, description, table_schema, table_name,
        geometry_type, srid, extent, default_visibility, metadata
    )
    VALUES (
        'CITE Maps Lines',
        'Seeded line features for OGC API Maps diagnostic conformance tests',
        'honua', 'features', 'LineString', 4326,
        ST_MakeEnvelope(-180, -90, 180, 90, 4326),
        TRUE,
        '{"accessPolicy":{"allowAnonymous":true}}'::jsonb
    )
    RETURNING layer_id
)
INSERT INTO honua.features (layer_id, geometry, attributes)
SELECT layer_id,
       ST_SetSRID(ST_GeomFromText('LINESTRING(-122.4194 37.7749, -122.2711 37.8044)'), 4326),
       jsonb_build_object('name', 'Bay Bridge Route', 'category', 'highway')
FROM line_layer
UNION ALL
SELECT layer_id,
       ST_SetSRID(ST_GeomFromText('LINESTRING(0.0 51.5074, 0.1276 51.5074, 0.1276 51.6)'), 4326),
       jsonb_build_object('name', 'M25 Segment', 'category', 'motorway')
FROM line_layer;

COMMIT;
