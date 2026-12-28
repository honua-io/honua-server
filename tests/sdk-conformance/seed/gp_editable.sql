-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Restores the editable points layer of sdk_conformance_gp (layer 72104) after mutating GP matrix runs.

SET LOCAL honua.snapshot_load = 'on';

DELETE FROM honua.features WHERE layer_id = 72104;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
SELECT
    721400000 + n,
    72104,
    ST_SetSRID(ST_MakePoint(-158.0 + 0.01 * n, 21.3 + 0.01 * (n % 5)), 4326),
    jsonb_build_object(
        'name', 'editable ' || n,
        'category', 'edit-' || (1 + (n % 2)),
        'status', CASE WHEN n % 2 = 0 THEN 'open' ELSE 'closed' END,
        'amount', n * 10)
FROM generate_series(1, 20) AS n;

SET LOCAL honua.snapshot_load TO DEFAULT;
