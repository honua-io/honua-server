-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Publishes the catalog rows to the active metadata graph and adds the settings the catalog rows
-- cannot express: the permanent filter, attachments, stable client ids, and which layers accept edits.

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
                ELSE '{}'::jsonb
            END ORDER BY position)
            FROM jsonb_array_elements(graph -> 'resources') WITH ORDINALITY AS item(resource, position)),
        'publications', (
            SELECT jsonb_agg(publication || CASE
                WHEN publication ->> 'storageBindingId' ~ '^storage-layer-7200[1-589]$'
                    AND publication ->> 'serviceId' = 'svc-sdk-conformance-feature'
                    THEN '{"capabilities": ["Query", "Extract"]}'::jsonb
                ELSE '{}'::jsonb
            END ORDER BY position)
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
