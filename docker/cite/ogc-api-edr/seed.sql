-- EDR fixture data; the server under test owns all catalog and raster schema.

BEGIN;

TRUNCATE honua.service_layers RESTART IDENTITY CASCADE;
TRUNCATE honua.layer_fields RESTART IDENTITY CASCADE;
TRUNCATE honua.raster_tiles RESTART IDENTITY CASCADE;
TRUNCATE honua.raster_statistics RESTART IDENTITY CASCADE;
TRUNCATE honua.raster_blocks RESTART IDENTITY CASCADE;
TRUNCATE honua.raster_data RESTART IDENTITY CASCADE;
TRUNCATE honua.layers RESTART IDENTITY CASCADE;
TRUNCATE honua.services RESTART IDENTITY CASCADE;

INSERT INTO honua.services (
    service_name,
    description,
    srid,
    supported_formats,
    capabilities,
    service_extent,
    metadata
)
VALUES (
    'cite',
    'Seeded coverage service for the OGC API EDR 1.0 CITE diagnostic',
    4326,
    ARRAY['image/tiff', 'image/png', 'image/jpeg'],
    ARRAY['Query', 'Extract'],
    ST_MakeEnvelope(-122.52, 37.68, -122.32, 37.86, 4326),
    '{"accessPolicy":{"allowAnonymous":true},"enabledProtocols":["OGC-API-Coverages"]}'::jsonb
);

INSERT INTO honua.layers (
    layer_id,
    layer_name,
    description,
    table_schema,
    table_name,
    primary_key_column,
    geometry_column,
    geometry_type,
    srid,
    extent,
    default_visibility,
    metadata,
    enabled
)
VALUES
    (
        101,
        'cite-dem-west',
        'Deterministic 16x16 rectified grid coverage for EDR CITE',
        'honua',
        'raster_data',
        'id',
        NULL,
        'None',
        4326,
        ST_MakeEnvelope(-122.52, 37.70, -122.36, 37.86, 4326),
        TRUE,
        '{"accessPolicy":{"allowAnonymous":true},"enabledProtocols":["OGC-API-Coverages"]}'::jsonb,
        TRUE
    ),
    (
        102,
        'cite-dem-east',
        'Second deterministic rectified grid coverage for EDR CITE',
        'honua',
        'raster_data',
        'id',
        NULL,
        'None',
        4326,
        ST_MakeEnvelope(-122.44, 37.68, -122.32, 37.80, 4326),
        TRUE,
        '{"accessPolicy":{"allowAnonymous":true},"enabledProtocols":["OGC-API-Coverages"]}'::jsonb,
        TRUE
    );

INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
VALUES
    ('cite', 101, 0),
    ('cite', 102, 1);

INSERT INTO honua.layer_fields (
    layer_id,
    field_name,
    field_type,
    field_order,
    nullable,
    description
)
VALUES
    (101, 'id', 'Integer', 0, FALSE, 'Raster identifier'),
    (102, 'id', 'Integer', 0, FALSE, 'Raster identifier');

-- Written as an import writes them: headers on raster_data, pixels in raster_blocks.
SELECT honua.insert_raster_data(
    p_layer_id => 101,
    p_name => 'cite-dem-west-primary',
    p_raster => ST_AddBand(
        ST_MakeEmptyRaster(16, 16, -122.52, 37.86, 0.01, -0.01, 0, 0, 4326),
        '32BF'::text,
        125.0,
        -9999.0),
    p_description => 'Constant elevation fixture for EDR CITE coverage 101',
    p_acquisition_date => '2024-01-01T00:00:00Z',
    p_created_at => '2024-01-01T00:00:00Z');

SELECT honua.insert_raster_data(
    p_layer_id => 102,
    p_name => 'cite-dem-east-primary',
    p_raster => ST_AddBand(
        ST_MakeEmptyRaster(24, 24, -122.44, 37.80, 0.005, -0.005, 0, 0, 4326),
        '32BF'::text,
        80.0,
        -9999.0),
    p_description => 'Constant elevation fixture for EDR CITE coverage 102',
    p_acquisition_date => '2024-01-02T00:00:00Z',
    p_created_at => '2024-01-02T00:00:00Z');

INSERT INTO honua.raster_statistics (
    raster_data_id,
    band_number,
    min_value,
    max_value,
    mean_value,
    std_dev,
    valid_pixel_count,
    nodata_pixel_count
)
SELECT
    id,
    1,
    CASE layer_id WHEN 101 THEN 125.0 ELSE 80.0 END,
    CASE layer_id WHEN 101 THEN 125.0 ELSE 80.0 END,
    CASE layer_id WHEN 101 THEN 125.0 ELSE 80.0 END,
    0.0,
    width * height,
    0
FROM honua.raster_data
ON CONFLICT (raster_data_id, band_number) DO UPDATE SET
    min_value = EXCLUDED.min_value,
    max_value = EXCLUDED.max_value,
    mean_value = EXCLUDED.mean_value,
    std_dev = EXCLUDED.std_dev,
    valid_pixel_count = EXCLUDED.valid_pixel_count,
    nodata_pixel_count = EXCLUDED.nodata_pixel_count,
    computed_at = NOW();

COMMIT;
