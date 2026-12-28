-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Publishes the catalog rows to the active metadata graph and adds the settings the catalog rows
-- cannot express: the permanent filter, attachments, stable client ids, which layers accept edits,
-- and the two layers (72010 and 72011) whose service layer numbers are each other's stored ids.

SELECT honua.seed_metadata_v2_compat_snapshot();

CREATE FUNCTION pg_temp.with_conformance_settings(graph jsonb) RETURNS jsonb
LANGUAGE sql IMMUTABLE AS $$
    SELECT graph || jsonb_build_object(
        'resources', (
            SELECT jsonb_agg(resource || CASE resource #>> '{metadata,id}'
                WHEN 'res-layer-72005' THEN
                    '{"permanentFilter": {"language": "geoservices-sql", "expression": "visibility = ''public''"}}'::jsonb
                WHEN 'res-layer-72006' THEN
                    '{"editing": {"globalIdField": "globalid", "supportsAttachments": true}}'::jsonb
                WHEN 'res-layer-72007' THEN
                    '{"editing": {"globalIdField": "globalid"}}'::jsonb
                WHEN 'res-layer-72101' THEN
                    '{"permanentFilter": {"language": "geoservices-sql", "expression": "visibility = ''public''"}}'::jsonb
                WHEN 'res-layer-72104' THEN
                    '{"editing": {"supportsAttachments": false}}'::jsonb
                ELSE '{}'::jsonb
            END ORDER BY position)
            FROM jsonb_array_elements(graph -> 'resources') WITH ORDINALITY AS item(resource, position)),
        'publications', (
            SELECT jsonb_agg(
                (publication || CASE
                    WHEN publication ->> 'storageBindingId' ~ '^storage-(image-)?layer-72010$'
                        THEN jsonb_build_object(
                            'metadata', (publication -> 'metadata') || '{"name": "72011"}'::jsonb,
                            'path', '72011',
                            'layerIndex', 72011,
                            'serviceLocalId', '72011')
                    WHEN publication ->> 'storageBindingId' ~ '^storage-(image-)?layer-72011$'
                        THEN jsonb_build_object(
                            'metadata', (publication -> 'metadata') || '{"name": "72010"}'::jsonb,
                            'path', '72010',
                            'layerIndex', 72010,
                            'serviceLocalId', '72010')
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
                END) || CASE
                    WHEN publication ->> 'storageBindingId' ~ '^storage-layer-(7200[1-589]|7201[01])$'
                        AND publication ->> 'serviceId' = 'svc-sdk-conformance-feature'
                        THEN '{"capabilities": ["Query", "Extract"]}'::jsonb
                    ELSE '{}'::jsonb
                END
                ORDER BY position)
            FROM jsonb_array_elements(graph -> 'publications') WITH ORDINALITY AS item(publication, position)))
$$;

UPDATE honua.metadata_v2_snapshots AS snapshot
SET document = pg_temp.with_conformance_settings(snapshot.document)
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

DROP FUNCTION pg_temp.with_conformance_settings(jsonb);
