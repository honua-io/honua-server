-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Publishes the catalog rows to the active metadata graph and adds the settings the catalog rows
-- cannot express: the permanent filter, attachments, stable client ids, which layers accept edits, and
-- the numbers of two services. In sdk_conformance_crossed each layer has the stored id of the other, and
-- sdk_conformance_processes counts from zero. OData and OGC API Features list the layers of all services
-- together, so these two speak neither.

SELECT honua.seed_metadata_v2_compat_snapshot();

CREATE FUNCTION pg_temp.only_public_rows() RETURNS jsonb
LANGUAGE sql IMMUTABLE AS $$
    SELECT '{"permanentFilter": {"language": "geoservices-sql", "expression": "visibility = ''public''"}}'::jsonb
$$;

CREATE FUNCTION pg_temp.with_conformance_settings(graph jsonb) RETURNS jsonb
LANGUAGE sql IMMUTABLE AS $$
    SELECT graph || jsonb_build_object(
        'services', (
            SELECT jsonb_agg(service || CASE
                WHEN service #>> '{metadata,id}' ~ '^svc-sdk-conformance-(crossed|processes)-feature$' THEN jsonb_build_object(
                    'protocols', (service -> 'protocols') - ARRAY['OData', 'OgcFeatures'],
                    'enabledProtocols', (service -> 'enabledProtocols') - ARRAY['OData', 'OgcFeatures'])
                ELSE '{}'::jsonb
            END ORDER BY position)
            FROM jsonb_array_elements(graph -> 'services') WITH ORDINALITY AS item(service, position)
            WHERE service #>> '{metadata,id}' !~ '^svc-sdk-conformance-(crossed|processes)-ogc$'),
        'resources', (
            SELECT jsonb_agg(resource || CASE resource #>> '{metadata,id}'
                WHEN 'res-layer-72005' THEN pg_temp.only_public_rows()
                WHEN 'res-layer-72021' THEN pg_temp.only_public_rows()
                WHEN 'res-layer-72006' THEN
                    '{"editing": {"globalIdField": "globalid", "supportsAttachments": true}}'::jsonb
                WHEN 'res-layer-72007' THEN
                    '{"editing": {"globalIdField": "globalid"}}'::jsonb
                ELSE '{}'::jsonb
            END ORDER BY position)
            FROM jsonb_array_elements(graph -> 'resources') WITH ORDINALITY AS item(resource, position)),
        'publications', (
            SELECT jsonb_agg(publication || CASE
                WHEN publication ->> 'storageBindingId' ~ '^storage-layer-7200[1-589]$'
                    AND publication ->> 'serviceId' = 'svc-sdk-conformance-feature'
                    THEN '{"capabilities": ["Query", "Extract"]}'::jsonb
                WHEN publication ->> 'serviceId' ~ '^svc-sdk-conformance-(crossed|processes)-(feature|map)$' THEN jsonb_build_object(
                    'layerIndex', own.number, 'path', own.number::text, 'serviceLocalId', own.number::text)
                ELSE '{}'::jsonb
            END ORDER BY position)
            FROM jsonb_array_elements(graph -> 'publications') WITH ORDINALITY AS item(publication, position)
            CROSS JOIN LATERAL (SELECT CASE
                WHEN publication ->> 'serviceId' ~ '-crossed-' THEN 72010 + 72011 - (publication ->> 'layerIndex')::integer
                ELSE (publication ->> 'layerIndex')::integer - 72021 END AS number) AS own
            WHERE publication ->> 'serviceId' !~ '^svc-sdk-conformance-(crossed|processes)-ogc$'))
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
DROP FUNCTION pg_temp.only_public_rows();
