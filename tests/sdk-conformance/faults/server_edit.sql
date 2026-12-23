-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- A server-side edit of the replica layer, applied between a client's pull and its next push:
-- ten rows added, ten changed and ten deleted. Applying it twice leaves the same rows.

DELETE FROM honua.features
WHERE layer_id = 72007
  AND (objectid BETWEEN 727000011 AND 727000020 OR objectid BETWEEN 727100001 AND 727100010);

UPDATE honua.features
SET attributes = attributes || '{"status": "server-edited"}'::jsonb,
    updated_at = NOW()
WHERE layer_id = 72007
  AND objectid BETWEEN 727000001 AND 727000010;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    727100000 + n,
    72007,
    ST_SetSRID(ST_MakePoint(-157.6, 21.3 + 0.005 * n), 4326),
    jsonb_build_object(
        'globalid', md5('sdk_conformance/replica/server-added/' || n)::uuid,
        'name', 'server added ' || n,
        'status', 'server-added',
        'amount', n)
FROM generate_series(1, 10) AS n;
