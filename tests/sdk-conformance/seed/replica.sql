-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Rows of the offline synchronization layer, and removal of every replica registered against the
-- service. The change trigger stays on: a replica created after this script starts from the
-- generation these rows were written at.

DELETE FROM honua.replica_conflicts WHERE service_id = 'sdk_conformance' OR layer_id = 72007;
DELETE FROM honua.replicas WHERE service_id = 'sdk_conformance' OR 72007 = ANY (layer_ids);
DELETE FROM honua.features WHERE layer_id = 72007;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    727000000 + n,
    72007,
    ST_SetSRID(ST_MakePoint(-157.9 + 0.005 * ((n - 1) % 50), 21.3 + 0.005 * ((n - 1) / 50)), 4326),
    jsonb_build_object(
        'globalid', md5('sdk_conformance/replica/' || n)::uuid,
        'name', 'replica ' || n,
        'status', 'seeded',
        'amount', (n * 31) % 100)
FROM generate_series(1, 2500) AS n;
