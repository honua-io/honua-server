// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Metadata;

internal static class MetadataV2CompatSnapshotSql
{
    internal const string CatalogSchemaPlaceholder = "__CATALOG_SCHEMA__";

    internal const string BuildDocumentFromV1Catalog =
        """
            WITH
            catalog_schema AS (
                SELECT CASE
                    WHEN left('__CATALOG_SCHEMA__', 1) = '"'
                        THEN replace(substring('__CATALOG_SCHEMA__' FROM 2 FOR length('__CATALOG_SCHEMA__') - 2), '""', '"')
                    ELSE '__CATALOG_SCHEMA__'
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
                    -- Anchor on layers (LEFT JOIN service_layers) so a bare layer with no
                    -- service publication still becomes a collection. Pre-cutover OGC API
                    -- Features listed every honua.layers row as a collection regardless of
                    -- whether a honua.services/service_layers row existed; the CITE OGC API
                    -- Features seed (docker/cite/ogc-api-features/seed.sql) and real
                    -- import-only deployments hit exactly that shape. Orphan layers are
                    -- given a synthetic per-layer service identity. (honua-server#1412.)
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
                    -- Access policy carried through from v1 service/layer metadata so a
                    -- service declared non-anonymous stays protected after compile. Defaults
                    -- to anonymous only when no policy was seeded. (honua-server#1345.)
                    COALESCE(s.metadata -> 'accessPolicy', jsonb_build_object('allowAnonymous', true)) AS service_access_policy,
                    COALESCE(l.metadata -> 'accessPolicy', jsonb_build_object('allowAnonymous', true)) AS layer_access_policy,
                    -- Temporal (time-aware) configuration carried through from v1 layer
                    -- metadata so a layer published with timeInfo (startTimeField /
                    -- endTimeField / trackIdField) compiles into the v2 resource's typed
                    -- temporal slot. Without this the GeoServices FeatureServer layer
                    -- metadata omits timeInfo and the temporalExtent resource cannot
                    -- resolve the dimension, so Esri time-aware clients can't discover it.
                    -- Only surfaced when a non-empty startTimeField is present. (honua-server#1910.)
                    CASE
                        WHEN NULLIF(l.metadata #>> '{timeInfo,startTimeField}', '') IS NOT NULL THEN
                            jsonb_strip_nulls(jsonb_build_object(
                                'startTimeField', l.metadata #>> '{timeInfo,startTimeField}',
                                'endTimeField', l.metadata #>> '{timeInfo,endTimeField}',
                                'trackIdField', l.metadata #>> '{timeInfo,trackIdField}'
                            ))
                        ELSE NULL
                    END AS layer_temporal,
                    -- Declared WMS/WMTS dimensions and the declared WFS encoding carried
                    -- through from v1 layer metadata into the v2 resource extensions, where
                    -- the WMS, WMTS and WFS handlers read them. Only object-valued keys are
                    -- carried, so a layer without them keeps an empty extensions object.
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
                FROM __CATALOG_SCHEMA__.layers l
                LEFT JOIN __CATALOG_SCHEMA__.service_layers sl ON sl.layer_id = l.layer_id
                LEFT JOIN __CATALOG_SCHEMA__.services s ON s.service_name = sl.service_name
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
                            FROM __CATALOG_SCHEMA__.layer_fields lf
                            WHERE lf.layer_id = layer_rows.layer_id
                        ), '[]'::jsonb),
                        'relationships', '[]'::jsonb,
                        'styleResourceIds', '[]'::jsonb,
                        'spatial', spatial,
                        'accessPolicy', layer_access_policy,
                        'status', (SELECT value FROM status_doc),
                        'extensions', layer_extensions
                    )
                    -- Attach the typed temporal slot only when the v1 layer declared a
                    -- start-time field, so non-time-aware layers stay free of a temporal
                    -- block (opt-in contract, docs/gis/temporal-animation-api.md). (#1910.)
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
                        -- The synthesis emits one V2 service per protocol family (feature/map/
                        -- image/ogc/stac) that all share the V1 service display name. Name-based
                        -- routing (MetadataV2GraphIndex.ServicesByName / FindService) is first-wins
                        -- on the lowest service id, which is always 'svc-<part>-feature'. Raster
                        -- protocols (WCS, OGC API Coverages, ImageServer) resolve the service by
                        -- name and then require that resolved service to advertise the protocol, so
                        -- the feature service must carry the full protocol union the way the
                        -- production publish path does (PostgreSqlLayerPublishingService.MetadataV2Graph
                        -- sets MetadataV2ServiceProtocols.All on a single service). Without Wcs here
                        -- the WCS GetCapabilities preflight 404s with OperationNotSupported even
                        -- though the raster-backed layers exist; without GPServer the GeoServices
                        -- GPServer service/task routes 404 with "GPServer is not enabled". (honua-server#1412.)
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
                'environment', @environment::text,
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
        """;
}
