-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Rows of the editable layer. The change trigger stays on.

DELETE FROM honua.attachments WHERE layer_id = 72006;
DELETE FROM honua.features WHERE layer_id = 72006;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    726000000 + n,
    72006,
    ST_SetSRID(ST_MakePoint(-157.9 + 0.01 * ((n - 1) % 10), 21.3 + 0.01 * ((n - 1) / 10)), 4326),
    jsonb_build_object(
        'globalid', md5('sdk_conformance/editable/' || n)::uuid,
        'name', 'editable ' || n,
        'status', CASE WHEN n % 4 = 0 THEN 'closed' ELSE 'open' END,
        'priority', 1 + n % 5,
        'amount', (n * 10.25)::numeric(12, 2),
        'details', jsonb_build_object('index', n, 'tags', jsonb_build_array('x', 'y')))
FROM generate_series(1, 100) AS n;
