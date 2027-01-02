-- Shared seed data for CI integration tests.
-- Used by: js-integration-tests, mcp-certification.
-- Idempotent: safe to re-run (ON CONFLICT / NOT EXISTS guards).
--
-- Apply this only to a database the server has already migrated: the server owns every
-- honua table, and this file inserts rows into them. It declares no tables.

INSERT INTO honua.sta_thing (id, name, description)
VALUES (1, 'Demo Air Quality Station', 'Synthetic air-quality monitoring station for the SensorThings Phase 1 demo')
ON CONFLICT (id) DO NOTHING;

INSERT INTO honua.sta_sensor (id, name, description, encoding_type, metadata)
VALUES (1, 'Demo Thermometer', 'Synthetic temperature sensor', 'application/pdf', 'https://example.org/sensors/demo-thermometer')
ON CONFLICT (id) DO NOTHING;

INSERT INTO honua.sta_observed_property (id, name, definition, description)
VALUES (1, 'Air Temperature', 'http://mmisw.org/ont/cf/parameter/air_temperature', 'Ambient air temperature')
ON CONFLICT (id) DO NOTHING;

INSERT INTO honua.sta_datastream (
    id, name, description, observation_type, unit_name, unit_symbol, unit_definition,
    thing_id, sensor_id, observed_property_id)
VALUES (
    1, 'Demo Air Temperature',
    'Synthetic air-temperature datastream for the SensorThings Phase 1 demo',
    'http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_Measurement',
    'degree Celsius', 'C', 'http://unitsofmeasure.org/ucum.html#para-30',
    1, 1, 1)
ON CONFLICT (id) DO NOTHING;

INSERT INTO honua.sta_observation (id, datastream_id, phenomenon_time, result_time, result, feature_of_interest_id)
SELECT gs, 1,
    (TIMESTAMPTZ '2026-01-01T00:00:00Z' + (gs * INTERVAL '1 hour')),
    (TIMESTAMPTZ '2026-01-01T00:00:00Z' + (gs * INTERVAL '1 hour')),
    15.0 + 10.0 * sin(gs::double precision),
    NULL::bigint
FROM generate_series(1, 48) AS gs
ON CONFLICT (id, phenomenon_time) DO NOTHING;

-- The seeded rows carry explicit ids: position each sequence after them, exactly as the
-- migration's setval block does.
SELECT setval('honua.sta_thing_id_seq', GREATEST(COALESCE(MAX(id), 0), 1), COALESCE(MAX(id), 0) > 0) FROM honua.sta_thing;
SELECT setval('honua.sta_sensor_id_seq', GREATEST(COALESCE(MAX(id), 0), 1), COALESCE(MAX(id), 0) > 0) FROM honua.sta_sensor;
SELECT setval('honua.sta_observed_property_id_seq', GREATEST(COALESCE(MAX(id), 0), 1), COALESCE(MAX(id), 0) > 0) FROM honua.sta_observed_property;
SELECT setval('honua.sta_datastream_id_seq', GREATEST(COALESCE(MAX(id), 0), 1), COALESCE(MAX(id), 0) > 0) FROM honua.sta_datastream;
SELECT setval('honua.sta_observation_id_seq', GREATEST(COALESCE(MAX(id), 0), 1), COALESCE(MAX(id), 0) > 0) FROM honua.sta_observation;

CREATE OR REPLACE FUNCTION honua.seed_metadata_v2_compat_snapshot()
RETURNS void
LANGUAGE plpgsql
AS $$
DECLARE
    target_environment text;
    snapshot_document jsonb;
    snapshot_etag text;
BEGIN
    FOREACH target_environment IN ARRAY ARRAY['default', 'Development', 'Test', 'Production']
    LOOP
        -- BEGIN GENERATED FROM MetadataV2CompatSnapshotSql.BuildDocumentFromV1Catalog
        WITH
        catalog_schema AS (
            SELECT CASE
                WHEN left('honua', 1) = '"'
                    THEN replace(substring('honua' FROM 2 FOR length('honua') - 2), '""', '"')
                ELSE 'honua'
            END AS value
        ),
        status_doc AS (
            SELECT jsonb_build_object('lifecycle', 'active', 'state', 'ready') AS value
        ),
        protocols AS (
            SELECT to_jsonb(ARRAY[
                'FeatureServer',
                'MapServer',
                'ImageServer',
                'GPServer',
                'OgcFeatures',
                'OGC-API-Maps',
                'OGC-API-Coverages',
                'OGC-API-Tiles',
                'Wfs20',
                'Wms',
                'Wmts',
                'Wcs',
                'OData',
                'Grpc',
                'Stac',
                'Terrain',
                'Elevation'
            ]::text[]) AS value
        ),
        legacy_layer_rows AS (
            SELECT
                COALESCE(sl.service_name, l.layer_name) AS service_name,
                COALESCE(s.description, '') AS service_description,
                COALESCE(s.capabilities, ARRAY['Query']::text[]) AS service_capabilities,
                l.layer_id,
                l.layer_name,
                COALESCE(l.description, '') AS layer_description,
                COALESCE(
                    NULLIF(l.table_schema, ''),
                    CASE WHEN l.table_name = 'features' THEN (SELECT value FROM catalog_schema) ELSE 'public' END
                ) AS table_schema,
                l.table_name,
                l.geometry_type,
                CASE
                    WHEN l.table_name = 'features'
                         AND (NULLIF(l.table_schema, '') IS NULL
                              OR l.table_schema = (SELECT value FROM catalog_schema)) THEN
                        COALESCE(l.storage_options, '{}'::jsonb) || jsonb_strip_nulls(jsonb_build_object(
                            'schemaName', COALESCE(NULLIF(l.table_schema, ''), (SELECT value FROM catalog_schema)),
                            'tableName', l.table_name,
                            'primaryKeyColumn', COALESCE(NULLIF(to_jsonb(l) ->> 'primary_key_column', ''), 'objectid'),
                            'attributesColumn', 'attributes',
                            'geometryColumn', COALESCE(NULLIF(to_jsonb(l) ->> 'geometry_column', ''), 'geometry'),
                            'layerDiscriminatorColumn', 'layer_id',
                            'storageSrid', COALESCE(NULLIF(NULLIF(to_jsonb(l) ->> 'storage_srid', '')::integer, 0), l.srid)
                        ))
                    ELSE
                        jsonb_strip_nulls(jsonb_build_object(
                            'sourceBacked', 'true',
                            'schemaName', COALESCE(NULLIF(l.table_schema, ''), 'public'),
                            'tableName', l.table_name,
                            'primaryKeyColumn', COALESCE(NULLIF(to_jsonb(l) ->> 'primary_key_column', ''), 'objectid'),
                            'geometryColumn', NULLIF(to_jsonb(l) ->> 'geometry_column', ''),
                            'storageSrid', COALESCE(NULLIF(NULLIF(to_jsonb(l) ->> 'storage_srid', '')::integer, 0), l.srid)
                        )) || COALESCE(l.storage_options, '{}'::jsonb)
                END AS storage_options,
                COALESCE(s.metadata -> 'accessPolicy', jsonb_build_object('allowAnonymous', true)) AS service_access_policy,
                COALESCE(l.metadata -> 'accessPolicy', jsonb_build_object('allowAnonymous', true)) AS layer_access_policy,
                CASE
                    WHEN NULLIF(l.metadata #>> '{timeInfo,startTimeField}', '') IS NOT NULL THEN
                        jsonb_strip_nulls(jsonb_build_object(
                            'startTimeField', l.metadata #>> '{timeInfo,startTimeField}',
                            'endTimeField', l.metadata #>> '{timeInfo,endTimeField}',
                            'trackIdField', l.metadata #>> '{timeInfo,trackIdField}'
                        ))
                    ELSE NULL
                END AS layer_temporal,
                (CASE WHEN jsonb_typeof(l.metadata -> 'wms') = 'object'
                      THEN jsonb_build_object('wms', l.metadata -> 'wms')
                      ELSE '{}'::jsonb END
                 || CASE WHEN jsonb_typeof(l.metadata -> 'wmts') = 'object'
                         THEN jsonb_build_object('wmts', l.metadata -> 'wmts')
                         ELSE '{}'::jsonb END
                 || CASE WHEN jsonb_typeof(l.metadata -> 'wfs') = 'object'
                         THEN jsonb_build_object('wfs', l.metadata -> 'wfs')
                         ELSE '{}'::jsonb END) AS layer_extensions,
                l.srid,
                CASE
                    WHEN l.extent IS NULL THEN NULL
                    WHEN l.srid IS NULL OR l.srid <= 0 OR ST_SRID(l.extent) = l.srid THEN l.extent
                    WHEN l.srid IN (3857, 102100, 102113, 900913, 3785) AND ST_SRID(l.extent) IN (0, 4326) THEN
                        ST_Transform(
                            ST_Intersection(
                                CASE WHEN ST_SRID(l.extent) = 0 THEN ST_SetSRID(l.extent, 4326) ELSE l.extent END,
                                ST_MakeEnvelope(-180.0, -85.05112878, 180.0, 85.05112878, 4326)
                            ),
                            3857
                        )
                    WHEN ST_SRID(l.extent) = 0 AND l.srid = 4326 THEN l.extent
                    ELSE NULL
                END AS projected_extent,
                COALESCE(
                    NULLIF(trim(both '-' from regexp_replace(lower(sl.service_name), '[^a-z0-9]+', '-', 'g')), ''),
                    'layer-' || l.layer_id::text
                ) AS service_part,
                l.layer_id::text AS layer_part
            FROM honua.layers l
            LEFT JOIN honua.service_layers sl ON sl.layer_id = l.layer_id
            LEFT JOIN honua.services s ON s.service_name = sl.service_name
            WHERE COALESCE((to_jsonb(l) ->> 'enabled')::boolean, true)
              AND NULLIF(to_jsonb(l) ->> 'source_connection_id', '') IS NULL
        ),
        layer_rows AS (
            SELECT
                legacy_layer_rows.*,
                jsonb_build_object(
                    'spatialReference', jsonb_build_object(
                        'srid', srid,
                        'crs', 'EPSG:' || srid::text,
                        'isGeographic', srid = 4326
                    ),
                    'geometryType', CASE regexp_replace(lower(COALESCE(geometry_type, '')), '[^a-z0-9]+', '', 'g')
                        WHEN '' THEN 'none'
                        WHEN 'none' THEN 'none'
                        WHEN 'point' THEN 'point'
                        WHEN 'multipoint' THEN 'multipoint'
                        WHEN 'line' THEN 'linestring'
                        WHEN 'linestring' THEN 'linestring'
                        WHEN 'polyline' THEN 'linestring'
                        WHEN 'multiline' THEN 'multilinestring'
                        WHEN 'multilinestring' THEN 'multilinestring'
                        WHEN 'polygon' THEN 'polygon'
                        WHEN 'multipolygon' THEN 'multipolygon'
                        WHEN 'geometrycollection' THEN 'geometrycollection'
                        WHEN 'geometry' THEN 'mixed'
                        WHEN 'mixed' THEN 'mixed'
                        ELSE 'mixed'
                    END,
                    'bbox', CASE
                        WHEN projected_extent IS NOT NULL AND NOT ST_IsEmpty(projected_extent) THEN jsonb_build_object(
                            'west', ST_XMin(projected_extent)::double precision,
                            'south', ST_YMin(projected_extent)::double precision,
                            'east', ST_XMax(projected_extent)::double precision,
                            'north', ST_YMax(projected_extent)::double precision
                        )
                    END
                ) AS spatial
            FROM legacy_layer_rows
        ),
        resource_rows AS (
            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object(
                        'id', 'res-layer-' || layer_part,
                        'name', layer_name,
                        'title', layer_name,
                        'description', layer_description,
                        'labels', '{}'::jsonb,
                        'annotations', '{}'::jsonb,
                        'keywords', '[]'::jsonb,
                        'themes', '[]'::jsonb
                    ),
                    'type', 'feature-dataset',
                    'storageBindingIds', jsonb_build_array('storage-layer-' || layer_part),
                    'primaryStorageBindingId', 'storage-layer-' || layer_part,
                    'policyIds', '[]'::jsonb,
                    'schemaFields', COALESCE((
                        SELECT jsonb_agg(
                            jsonb_build_object(
                                'name', lf.field_name,
                                'type', CASE regexp_replace(lower(COALESCE(lf.field_type, '')), '[^a-z0-9]+', '', 'g')
                                    WHEN 'string' THEN 'string'
                                    WHEN 'text' THEN 'string'
                                    WHEN 'integer' THEN 'integer'
                                    WHEN 'int' THEN 'integer'
                                    WHEN 'int32' THEN 'integer'
                                    WHEN 'long' THEN 'biginteger'
                                    WHEN 'bigint' THEN 'biginteger'
                                    WHEN 'int64' THEN 'biginteger'
                                    WHEN 'double' THEN 'double'
                                    WHEN 'float64' THEN 'double'
                                    WHEN 'float' THEN 'float'
                                    WHEN 'single' THEN 'float'
                                    WHEN 'decimal' THEN 'decimal'
                                    WHEN 'boolean' THEN 'boolean'
                                    WHEN 'bool' THEN 'boolean'
                                    WHEN 'datetime' THEN 'datetime'
                                    WHEN 'timestamp' THEN 'datetime'
                                    WHEN 'timestampoffset' THEN 'timestamp-offset'
                                    WHEN 'date' THEN 'date'
                                    WHEN 'time' THEN 'time'
                                    WHEN 'json' THEN 'json'
                                    WHEN 'jsonb' THEN 'json'
                                    WHEN 'binary' THEN 'binary'
                                    WHEN 'bytes' THEN 'binary'
                                    WHEN 'uuid' THEN 'uuid'
                                    WHEN 'guid' THEN 'uuid'
                                    WHEN 'geometry' THEN 'geometry'
                                    WHEN 'geography' THEN 'geography'
                                    ELSE 'unknown'
                                END,
                                'description', lf.description,
                                'nullable', lf.nullable,
                                'hidden', COALESCE((to_jsonb(lf) ->> 'hidden')::boolean, false),
                                'editable', CASE regexp_replace(lower(COALESCE(lf.field_type, '')), '[^a-z0-9]+', '', 'g')
                                    WHEN 'geometry' THEN false
                                    WHEN 'geography' THEN false
                                    ELSE true
                                END,
                                'semanticRoles', to_jsonb(array_remove(ARRAY[
                                    CASE WHEN lf.field_name = 'objectid' THEN 'id.primary' END,
                                    CASE WHEN lf.field_name IN ('shape', 'geometry') THEN 'geometry.primary' END
                                ], NULL))
                            )
                            ORDER BY lf.field_order
                        )
                        FROM honua.layer_fields lf
                        WHERE lf.layer_id = layer_rows.layer_id
                    ), '[]'::jsonb),
                    'relationships', '[]'::jsonb,
                    'styleResourceIds', '[]'::jsonb,
                    'spatial', spatial,
                    'accessPolicy', layer_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', layer_extensions
                )
                || CASE WHEN layer_temporal IS NOT NULL
                        THEN jsonb_build_object('temporal', layer_temporal)
                        ELSE '{}'::jsonb END
                AS value,
                ('res-layer-' || layer_part) AS sort_key
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object(
                        'id', 'res-image-layer-' || layer_part,
                        'name', layer_name || ' imagery',
                        'title', layer_name,
                        'description', layer_description,
                        'labels', '{}'::jsonb,
                        'annotations', '{}'::jsonb,
                        'keywords', '[]'::jsonb,
                        'themes', '[]'::jsonb
                    ),
                    'type', 'raster-dataset',
                    'storageBindingIds', jsonb_build_array('storage-image-layer-' || layer_part),
                    'primaryStorageBindingId', 'storage-image-layer-' || layer_part,
                    'policyIds', '[]'::jsonb,
                    'schemaFields', '[]'::jsonb,
                    'relationships', '[]'::jsonb,
                    'styleResourceIds', '[]'::jsonb,
                    'spatial', spatial,
                    'accessPolicy', layer_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('res-image-layer-' || layer_part) AS sort_key
            FROM layer_rows
        ),
        storage_rows AS (
            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'storage-layer-' || layer_part, 'name', 'storage-layer-' || layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'connectionId', NULL,
                    'storageType', 'relational-table',
                    'locator', table_schema || '.' || table_name,
                    'storageLayerId', layer_id,
                    'capabilities', to_jsonb(ARRAY['query', 'filter', 'sort', 'aggregate', 'edit', 'transactions', 'render', 'tile', 'search']::text[]),
                    'options', storage_options,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('storage-layer-' || layer_part) AS sort_key
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'storage-image-layer-' || layer_part, 'name', 'storage-image-layer-' || layer_part),
                    'resourceId', 'res-image-layer-' || layer_part,
                    'connectionId', NULL,
                    'storageType', 'relational-table',
                    'locator', (SELECT value FROM catalog_schema) || '.raster_data',
                    'storageLayerId', layer_id,
                    'capabilities', to_jsonb(ARRAY['query', 'filter', 'render', 'tile', 'download']::text[]),
                    'options', '{}'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('storage-image-layer-' || layer_part) AS sort_key
            FROM layer_rows
        ),
        service_names AS (
            SELECT DISTINCT service_name, service_part, service_access_policy, service_capabilities
            FROM layer_rows
        ),
        service_rows AS (
            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-feature', 'name', service_name, 'title', service_name),
                    'serviceType', 'esri-feature-service',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['FeatureServer', 'MapServer', 'ImageServer', 'GPServer', 'OData', 'Grpc', 'OgcFeatures', 'Wfs20', 'Wms', 'Wmts', 'Wcs', 'OGC-API-Maps', 'OGC-API-Tiles', 'OGC-API-Coverages', 'Terrain', 'Elevation']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['FeatureServer', 'MapServer', 'ImageServer', 'GPServer', 'OData', 'Grpc', 'OgcFeatures', 'Wfs20', 'Wms', 'Wmts', 'Wcs', 'OGC-API-Maps', 'OGC-API-Tiles', 'OGC-API-Coverages', 'Terrain', 'Elevation']::text[]),
                    'options', jsonb_build_object('capabilities', to_jsonb(service_capabilities)),
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-feature') AS sort_key
            FROM service_names

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-map', 'name', service_name, 'title', service_name),
                    'serviceType', 'esri-map-service',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['MapServer', 'Wms', 'Wmts', 'OGC-API-Maps', 'OGC-API-Tiles']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['MapServer', 'Wms', 'Wmts', 'OGC-API-Maps', 'OGC-API-Tiles']::text[]),
                    'options', '{}'::jsonb,
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-map') AS sort_key
            FROM service_names

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-image', 'name', service_name, 'title', service_name),
                    'serviceType', 'esri-image-service',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['ImageServer', 'Wcs', 'OGC-API-Coverages', 'Terrain', 'Elevation']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['ImageServer', 'Wcs', 'OGC-API-Coverages', 'Terrain', 'Elevation']::text[]),
                    'options', '{}'::jsonb,
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-image') AS sort_key
            FROM service_names

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-ogc', 'name', service_name, 'title', service_name),
                    'serviceType', 'ogc-api-features',
                    'route', '/ogc/features',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['OgcFeatures', 'Wfs20']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['OgcFeatures', 'Wfs20']::text[]),
                    'options', '{}'::jsonb,
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-ogc') AS sort_key
            FROM service_names

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-stac', 'name', service_name, 'title', service_name),
                    'serviceType', 'stac-api',
                    'route', '/stac',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['Stac']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['Stac']::text[]),
                    'options', '{}'::jsonb,
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-stac') AS sort_key
            FROM service_names
        ),
        publication_rows AS (
            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object(
                        'id', 'pub-' || service_part || '-image-' || layer_part,
                        'name', layer_part,
                        'title', layer_name,
                        'description', service_description
                    ),
                    'resourceId', 'res-image-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-image',
                    'storageBindingId', 'storage-image-layer-' || layer_part,
                    'publicationType', 'esri-image-layer',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', '[]'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                0 AS sort_order
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'pub-' || service_part || '-ogc-' || layer_part, 'name', layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-ogc',
                    'storageBindingId', 'storage-layer-' || layer_part,
                    'publicationType', 'ogc-collection',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', '[]'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                1 AS sort_order
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'pub-' || service_part || '-feature-' || layer_part, 'name', layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-feature',
                    'storageBindingId', 'storage-layer-' || layer_part,
                    'publicationType', 'esri-feature-layer',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', to_jsonb(service_capabilities),
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                2 AS sort_order
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'pub-' || service_part || '-map-' || layer_part, 'name', layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-map',
                    'storageBindingId', 'storage-layer-' || layer_part,
                    'publicationType', 'esri-map-layer',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', '[]'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                3 AS sort_order
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'pub-' || service_part || '-stac-' || layer_part, 'name', layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-stac',
                    'storageBindingId', 'storage-layer-' || layer_part,
                    'publicationType', 'stac-collection',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', '[]'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                4 AS sort_order
            FROM layer_rows
        )
        SELECT jsonb_build_object(
            'schemaVersion', '2.0.0-alpha.1',
            'apiVersion', 'metadata.honua.io/v2alpha1',
            'revision', 1,
            'environment', target_environment,
            'generatedAt', '2024-01-01T00:00:00Z',
            'namespaces', jsonb_build_array('test'),
            'metadata', jsonb_build_object(
                'id', 'ci-compatibility-seed',
                'name', 'ci-compatibility-seed',
                'title', 'CI compatibility seed'
            ),
            'catalogs', '[]'::jsonb,
            'resources', COALESCE((SELECT jsonb_agg(value ORDER BY sort_key) FROM (SELECT DISTINCT value, sort_key FROM resource_rows) dr), '[]'::jsonb),
            'connections', jsonb_build_array(jsonb_build_object(
                'metadata', jsonb_build_object('id', 'conn-postgres', 'name', 'postgres'),
                'type', 'managed',
                'provider', 'postgres',
                'status', (SELECT value FROM status_doc)
            )),
            'storageBindings', COALESCE((SELECT jsonb_agg(value ORDER BY sort_key) FROM (SELECT DISTINCT value, sort_key FROM storage_rows) sr), '[]'::jsonb),
            'services', COALESCE((SELECT jsonb_agg(value ORDER BY sort_key) FROM (SELECT DISTINCT value, sort_key FROM service_rows) svc), '[]'::jsonb),
            'publications', COALESCE((SELECT jsonb_agg(value ORDER BY service_part, layer_id, sort_order) FROM publication_rows), '[]'::jsonb),
            'projectionProfiles', '[]'::jsonb,
            'policies', '[]'::jsonb,
            'roles', '[]'::jsonb,
            'extensionPoints', '[]'::jsonb
        )
        -- END GENERATED FROM MetadataV2CompatSnapshotSql.BuildDocumentFromV1Catalog
        INTO snapshot_document;

        -- Layer fixture-specific field max_length onto compiled feature-dataset schemaFields.
        SELECT jsonb_set(
            snapshot_document,
            '{resources}',
            COALESCE((
                SELECT jsonb_agg(
                    CASE
                        WHEN resource ->> 'type' = 'feature-dataset'
                             AND (resource #>> '{metadata,id}') LIKE 'res-layer-%' THEN
                            jsonb_set(
                                resource,
                                '{schemaFields}',
                                COALESCE((
                                    SELECT jsonb_agg(
                                        field_elem || jsonb_build_object('length', lf.max_length)
                                        ORDER BY ord
                                    )
                                    FROM jsonb_array_elements(COALESCE(resource -> 'schemaFields', '[]'::jsonb))
                                         WITH ORDINALITY AS sf(field_elem, ord)
                                    LEFT JOIN honua.layer_fields lf
                                      ON lf.layer_id = substring(resource #>> '{metadata,id}' FROM '^res-layer-([0-9]+)$')::integer
                                     AND lf.field_name = field_elem ->> 'name'
                                ), '[]'::jsonb)
                            )
                        ELSE resource
                    END
                    ORDER BY res_ord
                )
                FROM jsonb_array_elements(COALESCE(snapshot_document -> 'resources', '[]'::jsonb))
                     WITH ORDINALITY AS r(resource, res_ord)
            ), '[]'::jsonb)
        )
        INTO snapshot_document;

        snapshot_etag := '"' || md5(snapshot_document::text) || '"';

        INSERT INTO honua.metadata_v2_snapshots (
            environment,
            revision,
            schema_version,
            api_version,
            document,
            etag,
            generated_at
        )
        VALUES (
            target_environment,
            1,
            '2.0.0-alpha.1',
            'metadata.honua.io/v2alpha1',
            snapshot_document,
            snapshot_etag,
            NOW()
        )
        ON CONFLICT (environment, revision) DO UPDATE SET
            document = EXCLUDED.document,
            etag = EXCLUDED.etag,
            generated_at = EXCLUDED.generated_at;

        INSERT INTO honua.metadata_v2_current (environment, revision, etag)
        VALUES (target_environment, 1, snapshot_etag)
        ON CONFLICT (environment) DO UPDATE SET
            revision = EXCLUDED.revision,
            etag = EXCLUDED.etag,
            activated_at = NOW();
    END LOOP;
END;
$$;

-- Base test service
INSERT INTO honua.services (
    service_name, description, srid,
    supported_formats, capabilities, service_extent
)
VALUES (
    'test_service', 'Test Feature Service', 4326,
    ARRAY['JSON', 'GeoJSON'],
    ARRAY['Query', 'Extract', 'Create', 'Update', 'Delete'],
    ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326)
)
ON CONFLICT (service_name) DO UPDATE SET
    description = EXCLUDED.description,
    srid = EXCLUDED.srid,
    supported_formats = EXCLUDED.supported_formats,
    capabilities = EXCLUDED.capabilities,
    service_extent = EXCLUDED.service_extent,
    updated_at = NOW();

UPDATE honua.services
SET metadata = jsonb_build_object('accessPolicy', jsonb_build_object('allowAnonymous', true))
WHERE service_name = 'test_service';

-- Base test layer (layer 0, Point)
INSERT INTO honua.layers (
    layer_id, layer_name, description, table_schema, table_name,
    geometry_type, srid, extent, default_visibility
)
VALUES (
    -- Layer 0 is a Point layer: esri-leaflet's FeatureLayer (and other consumers) require a concrete
    -- geometryType to render. The heterogeneous JS geometry round-trip suite uses the dedicated
    -- 'Mixed' layer 1 seeded below instead, so it isn't constrained to a single geometry family.
    0, 'Test Layer', 'Default layer for integration tests',
    'honua', 'features', 'Point', 4326,
    ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326), true
)
ON CONFLICT (layer_id) DO UPDATE SET
    layer_name = EXCLUDED.layer_name,
    description = EXCLUDED.description,
    table_schema = EXCLUDED.table_schema,
    table_name = EXCLUDED.table_name,
    geometry_type = EXCLUDED.geometry_type,
    srid = EXCLUDED.srid,
    extent = EXCLUDED.extent,
    default_visibility = EXCLUDED.default_visibility;

UPDATE honua.layers
SET metadata = jsonb_build_object('accessPolicy', jsonb_build_object('allowAnonymous', true))
WHERE layer_id = 0;

-- Layer 0 fields — core set
INSERT INTO honua.layer_fields (
    layer_id, field_name, field_type, field_order,
    max_length, nullable, default_value, description
)
VALUES
    (0, 'objectid', 'Integer', 0, NULL, false, NULL, 'Object ID'),
    (0, 'name', 'String', 1, 255, true, NULL, 'Name'),
    (0, 'description', 'String', 2, 1024, true, NULL, 'Description'),
    (0, 'shape', 'Geometry', 3, NULL, true, NULL, 'Geometry')
ON CONFLICT (layer_id, field_name) DO NOTHING;

-- Layer 0 fields — extended set
INSERT INTO honua.layer_fields (
    layer_id, field_name, field_type, field_order,
    max_length, nullable, default_value, description
)
VALUES
    (0, 'status', 'String', 4, 64, true, NULL, 'Status'),
    (0, 'count', 'Integer', 5, NULL, true, NULL, 'Count'),
    (0, 'ratio', 'Double', 6, NULL, true, NULL, 'Ratio'),
    (0, 'active', 'Boolean', 7, NULL, true, NULL, 'Active flag'),
    (0, 'created_at', 'DateTime', 8, NULL, true, NULL, 'Created timestamp'),
    (0, 'event_date', 'Date', 9, NULL, true, NULL, 'Event date'),
    (0, 'event_time', 'Time', 10, NULL, true, NULL, 'Event time'),
    (0, 'uid', 'Uuid', 11, NULL, true, NULL, 'Unique identifier'),
    (0, 'tags', 'Json', 12, NULL, true, NULL, 'Tag array'),
    (0, 'numbers', 'Json', 13, NULL, true, NULL, 'Number array')
ON CONFLICT (layer_id, field_name) DO NOTHING;

-- Bind layer 0 to test_service
INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
VALUES ('test_service', 0, 0)
ON CONFLICT (service_name, layer_id) DO NOTHING;

-- Dedicated 'Mixed' layer (layer 1) for the heterogeneous JS geometry round-trip suite. The edit-time
-- geometry-type enforcement treats a Mixed layer as unconstrained, so point/line/polygon adds all
-- succeed here without forcing layer 0 (a Point layer that esri-leaflet's FeatureLayer needs) to drop
-- its concrete geometryType. The seed_metadata_v2_compat_snapshot() call below picks this layer up.
INSERT INTO honua.layers (
    layer_id, layer_name, description, table_schema, table_name,
    geometry_type, srid, extent, default_visibility
)
VALUES (
    1, 'Mixed Geometry Test Layer', 'Heterogeneous-geometry layer for JS round-trip tests',
    'honua', 'features', 'Mixed', 4326,
    ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326), true
)
ON CONFLICT (layer_id) DO UPDATE SET
    layer_name = EXCLUDED.layer_name,
    description = EXCLUDED.description,
    table_schema = EXCLUDED.table_schema,
    table_name = EXCLUDED.table_name,
    geometry_type = EXCLUDED.geometry_type,
    srid = EXCLUDED.srid,
    extent = EXCLUDED.extent,
    default_visibility = EXCLUDED.default_visibility;

UPDATE honua.layers
SET metadata = jsonb_build_object('accessPolicy', jsonb_build_object('allowAnonymous', true))
WHERE layer_id = 1;

INSERT INTO honua.layer_fields (
    layer_id, field_name, field_type, field_order,
    max_length, nullable, default_value, description
)
VALUES
    (1, 'objectid', 'Integer', 0, NULL, false, NULL, 'Object ID'),
    (1, 'name', 'String', 1, 255, true, NULL, 'Name'),
    (1, 'description', 'String', 2, 1024, true, NULL, 'Description'),
    (1, 'shape', 'Geometry', 3, NULL, true, NULL, 'Geometry')
ON CONFLICT (layer_id, field_name) DO NOTHING;

INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
VALUES ('test_service', 1, 1)
ON CONFLICT (service_name, layer_id) DO NOTHING;

-- Deterministic feature rows for the dedicated 'Mixed' layer (layer 1). Layer 1
-- is advertised as the 'mixed_geometry_test_layer' WFS/OGC feature type, but it
-- was previously seeded empty and only populated at runtime by the geometry
-- round-trip applyEdits suite. That left every read-only consumer of layer 1 —
-- notably the WFS GetFeature suite's discoverTypeWithFeatures(), which scans the
-- advertised types for one that returns parseable features — depending solely on
-- layer 0 ('test_layer'). Layer 0 is the single Point layer every other
-- concurrent JS lane (apply-edits/query/geometry, all HONUA_LAYER_ID=0) mutates,
-- so a single transient failure on its first GetFeature left the WFS suite with
-- no populated fallback type and failed the whole lane ("No WFS FeatureType
-- produced parseable features"). Seed layer 1 with stable, heterogeneous
-- geometries (point/line/polygon — valid for a Mixed layer) so the suite always
-- has a second populated, low-contention type and additionally exercises GML
-- decode of non-point geometry. Runtime applyEdits rows are additive on top.
WITH mixed_seed AS (
    SELECT *
    FROM (
        VALUES
            ('mixed_point',   'active',   1, 1.25, true,  '00000000-0000-0000-0000-000000000101', 'POINT(-122.4400 37.7600)'),
            ('mixed_line',    'active',   2, 2.50, true,  '00000000-0000-0000-0000-000000000102', 'LINESTRING(-122.4500 37.7500, -122.4300 37.7700)'),
            ('mixed_polygon', 'inactive', 3, 3.75, false, '00000000-0000-0000-0000-000000000103', 'POLYGON((-122.4600 37.7400, -122.4200 37.7400, -122.4200 37.7800, -122.4600 37.7800, -122.4600 37.7400))')
    ) AS seed(name, status, feature_count, ratio, active_flag, uid, wkt)
)
INSERT INTO honua.features (layer_id, geometry, attributes)
SELECT
    1,
    ST_SetSRID(ST_GeomFromText(wkt), 4326),
    jsonb_build_object(
        'name', name,
        'status', status,
        'count', feature_count,
        'ratio', ratio,
        'active', active_flag,
        'uid', uid
    )
FROM mixed_seed
WHERE NOT EXISTS (
    SELECT 1
    FROM honua.features
    WHERE layer_id = 1
);

-- Deterministic feature rows for CI lanes that only apply base-schema.sql.
-- Keep these aligned with the JS/Python shared test attributes so query
-- contracts validate against a populated layer instead of an empty catalog.
WITH seeded_features AS (
    SELECT *
    FROM (
        VALUES
            ('alpha',   'active',   1,  1.25, true,  '2024-01-01T12:00:00Z', '2024-02-01', '12:34:56', '00000000-0000-0000-0000-000000000001', '["red","blue"]'::jsonb, '[0,1,2]'::jsonb, NULL::text,            'POINT(-122.4900 37.7100)'),
            ('beta',    'inactive', 2,  2.50, false, '2024-01-02T12:00:00Z', '2024-02-02', '12:34:56', '00000000-0000-0000-0000-000000000002', '["green"]'::jsonb,      '[1,2,3]'::jsonb, 'description_1',     'POINT(-122.4750 37.7200)'),
            ('gamma',   'active',   3,  3.75, true,  '2024-01-03T12:00:00Z', '2024-02-03', '12:34:56', '00000000-0000-0000-0000-000000000003', '["red","blue"]'::jsonb, '[2,3,4]'::jsonb, 'description_2',     'POINT(-122.4600 37.7300)'),
            ('delta',   'inactive', 4,  5.00, false, '2024-01-04T12:00:00Z', '2024-02-04', '12:34:56', '00000000-0000-0000-0000-000000000004', '["green"]'::jsonb,      '[3,4,5]'::jsonb, NULL::text,            'POINT(-122.4450 37.7400)'),
            ('epsilon', 'active',   5,  6.25, true,  '2024-01-05T12:00:00Z', '2024-02-05', '12:34:56', '00000000-0000-0000-0000-000000000005', '["red","blue"]'::jsonb, '[4,5,6]'::jsonb, 'description_4',     'POINT(-122.4300 37.7500)'),
            ('zeta',    'inactive', 6,  7.50, false, '2024-01-06T12:00:00Z', '2024-02-06', '12:34:56', '00000000-0000-0000-0000-000000000006', '["green"]'::jsonb,      '[5,6,7]'::jsonb, 'description_5',     'POINT(-122.4150 37.7600)'),
            ('eta',     'active',   7,  8.75, true,  '2024-01-07T12:00:00Z', '2024-02-07', '12:34:56', '00000000-0000-0000-0000-000000000007', '["red","blue"]'::jsonb, '[6,7,8]'::jsonb, NULL::text,            'POINT(-122.4194 37.7749)'),
            ('theta',   'inactive', 8, 10.00, false, '2024-01-08T12:00:00Z', '2024-02-08', '12:34:56', '00000000-0000-0000-0000-000000000008', '["green"]'::jsonb,      '[7,8,9]'::jsonb, 'description_7',     'POINT(-122.3850 37.7800)'),
            ('iota',    'active',   9, 11.25, true,  '2024-01-09T12:00:00Z', '2024-02-09', '12:34:56', '00000000-0000-0000-0000-000000000009', '["red","blue"]'::jsonb, '[8,9,10]'::jsonb, 'description_8',    'POINT(-122.3700 37.7900)'),
            ('lambda',  'inactive',10, 12.50, false, '2024-01-10T12:00:00Z', '2024-02-10', '12:34:56', '00000000-0000-0000-0000-000000000010', '["green"]'::jsonb,      '[9,10,11]'::jsonb, NULL::text,          NULL::text)
    ) AS seed(
        name,
        status,
        feature_count,
        ratio,
        active_flag,
        created_at,
        event_date,
        event_time,
        uid,
        tags,
        numbers,
        description,
        wkt
    )
)
INSERT INTO honua.features (layer_id, geometry, attributes)
SELECT
    0,
    CASE
        WHEN wkt IS NULL THEN NULL
        ELSE ST_SetSRID(ST_GeomFromText(wkt), 4326)
    END,
    jsonb_build_object(
        'name', name,
        'status', status,
        'count', feature_count,
        'ratio', ratio,
        'active', active_flag,
        'created_at', created_at,
        'event_date', event_date,
        'event_time', event_time,
        'uid', uid,
        'tags', tags,
        'numbers', numbers,
        'description', description
    )
FROM seeded_features
WHERE NOT EXISTS (
    SELECT 1
    FROM honua.features
    WHERE layer_id = 0
);

-- Deterministic one-band raster for OGC API Maps and ImageServer client lanes.
DO $$
DECLARE
    v_raster_id bigint;
    v_raster raster := ST_AddBand(
        ST_MakeEmptyRaster(64, 64, -122.5, 37.84, 0.00234375, -0.0021875, 0, 0, 4326),
        '8BUI'::text,
        128,
        0);
BEGIN
    SELECT id INTO v_raster_id
    FROM honua.raster_data
    WHERE layer_id = 0 AND name = 'Test Raster'
    LIMIT 1;

    IF v_raster_id IS NULL THEN
        v_raster_id := honua.insert_raster_data(
            0,
            'Test Raster',
            v_raster,
            'Deterministic raster for client compatibility tests');
    END IF;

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
    VALUES (v_raster_id, 1, 128, 128, 128, 0, 4096, 0)
    ON CONFLICT (raster_data_id, band_number) DO UPDATE SET
        min_value = EXCLUDED.min_value,
        max_value = EXCLUDED.max_value,
        mean_value = EXCLUDED.mean_value,
        std_dev = EXCLUDED.std_dev,
        valid_pixel_count = EXCLUDED.valid_pixel_count,
        nodata_pixel_count = EXCLUDED.nodata_pixel_count,
        computed_at = NOW();
END
$$;

SELECT honua.seed_metadata_v2_compat_snapshot();
