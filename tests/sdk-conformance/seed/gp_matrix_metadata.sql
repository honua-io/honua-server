-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Publishes sdk_conformance_gp layers to the active metadata graph and attaches the permanent
-- filter on gp_points (layer 72101) so layer-aware GP tools observe it during execution.
-- Any existing permanentFilter or editing settings on other resources (such as sdk_conformance)
-- are preserved across the snapshot rebuild.

CREATE TEMPORARY TABLE gp_prev_resource_settings ON COMMIT DROP AS
SELECT
    active.environment,
    resource #>> '{metadata,id}' AS resource_id,
    jsonb_strip_nulls(jsonb_build_object(
        'permanentFilter', resource -> 'permanentFilter',
        'editing', resource -> 'editing')) AS settings
FROM honua.metadata_v2_current AS active
JOIN honua.metadata_v2_snapshots AS snapshot USING (environment, revision)
CROSS JOIN LATERAL jsonb_array_elements(snapshot.document -> 'resources') AS resource
WHERE resource ? 'permanentFilter' OR resource ? 'editing';

CREATE TEMPORARY TABLE gp_prev_publication_settings ON COMMIT DROP AS
SELECT
    active.environment,
    publication ->> 'serviceId' AS service_id,
    publication ->> 'storageBindingId' AS storage_binding_id,
    jsonb_strip_nulls(jsonb_build_object(
        'metadata', publication -> 'metadata',
        'path', publication -> 'path',
        'layerIndex', publication -> 'layerIndex',
        'serviceLocalId', publication -> 'serviceLocalId',
        'capabilities', publication -> 'capabilities')) AS settings
FROM honua.metadata_v2_current AS active
JOIN honua.metadata_v2_snapshots AS snapshot USING (environment, revision)
CROSS JOIN LATERAL jsonb_array_elements(snapshot.document -> 'publications') AS publication
WHERE publication ->> 'storageBindingId' ~ '^storage-(image-)?layer-720';

SELECT honua.seed_metadata_v2_compat_snapshot();

UPDATE honua.metadata_v2_snapshots AS snapshot
SET document = snapshot.document || jsonb_build_object(
    'resources', (
        SELECT jsonb_agg(
            resource
            || COALESCE((SELECT prev.settings FROM gp_prev_resource_settings AS prev
                         WHERE prev.environment = snapshot.environment
                           AND prev.resource_id = resource #>> '{metadata,id}'), '{}'::jsonb)
            || CASE resource #>> '{metadata,id}'
                WHEN 'res-layer-72101' THEN
                    '{"permanentFilter": {"language": "geoservices-sql", "expression": "visibility = ''public''"}}'::jsonb
                WHEN 'res-layer-72104' THEN
                    '{"editing": {"supportsAttachments": false}}'::jsonb
                ELSE '{}'::jsonb
            END
            ORDER BY position)
        FROM jsonb_array_elements(snapshot.document -> 'resources') WITH ORDINALITY AS item(resource, position)),
    'publications', (
        SELECT jsonb_agg(
            publication
            || COALESCE((SELECT prev.settings FROM gp_prev_publication_settings AS prev
                         WHERE prev.environment = snapshot.environment
                           AND prev.service_id = publication ->> 'serviceId'
                           AND prev.storage_binding_id = publication ->> 'storageBindingId'), '{}'::jsonb)
            || CASE
                WHEN publication ->> 'storageBindingId' ~ '^storage-(image-)?layer-72101$'
                    THEN jsonb_build_object(
                        'metadata', (publication -> 'metadata') || '{"name": "2"}'::jsonb,
                        'path', '2',
                        'layerIndex', 2,
                        'serviceLocalId', '2')
                WHEN publication ->> 'storageBindingId' ~ '^storage-(image-)?layer-72102$'
                    THEN jsonb_build_object(
                        'metadata', (publication -> 'metadata') || '{"name": "0"}'::jsonb,
                        'path', '0',
                        'layerIndex', 0,
                        'serviceLocalId', '0')
                WHEN publication ->> 'storageBindingId' ~ '^storage-(image-)?layer-72103$'
                    THEN jsonb_build_object(
                        'metadata', (publication -> 'metadata') || '{"name": "1"}'::jsonb,
                        'path', '1',
                        'layerIndex', 1,
                        'serviceLocalId', '1')
                WHEN publication ->> 'storageBindingId' ~ '^storage-(image-)?layer-72104$'
                    THEN jsonb_build_object(
                        'metadata', (publication -> 'metadata') || '{"name": "5"}'::jsonb,
                        'path', '5',
                        'layerIndex', 5,
                        'serviceLocalId', '5')
                ELSE '{}'::jsonb
            END
            ORDER BY position)
        FROM jsonb_array_elements(snapshot.document -> 'publications') WITH ORDINALITY AS item(publication, position)))
FROM honua.metadata_v2_current AS active
WHERE active.environment = snapshot.environment
  AND active.revision = snapshot.revision;

UPDATE honua.metadata_v2_snapshots AS snapshot
SET etag = '"' || md5(snapshot.document::text) || '"'
FROM honua.metadata_v2_current AS active
WHERE active.environment = snapshot.environment
  AND active.revision = snapshot.revision;

UPDATE honua.metadata_v2_current AS active
SET etag = snapshot.etag,
    activated_at = NOW()
FROM honua.metadata_v2_snapshots AS snapshot
WHERE active.environment = snapshot.environment
  AND active.revision = snapshot.revision;
