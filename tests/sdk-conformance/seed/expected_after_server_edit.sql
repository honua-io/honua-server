-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- The replica layer as it stands after faults/server_edit.sql, with the ids that script touched.

SELECT pg_temp.layer_totals(72007) || jsonb_build_object(
    'amountSum', sum((attributes ->> 'amount')::bigint),
    'addedIds', jsonb_agg(objectid ORDER BY objectid) FILTER (WHERE attributes ->> 'status' = 'server-added'),
    'updatedIds', jsonb_agg(objectid ORDER BY objectid) FILTER (WHERE attributes ->> 'status' = 'server-edited'),
    'updatedStatus', max(attributes ->> 'status') FILTER (WHERE objectid = 727000001),
    'deletedIds', (
        SELECT jsonb_agg(objectid ORDER BY objectid)
        FROM seeded_replica_ids
        WHERE objectid NOT IN (SELECT objectid FROM honua.features WHERE layer_id = 72007)),
    'rowsSha256', encode(sha256(convert_to(string_agg(
        concat_ws('|', objectid, attributes ->> 'globalid', attributes ->> 'name', attributes ->> 'status', attributes ->> 'amount'),
        ',' ORDER BY objectid), 'UTF8')), 'hex')) AS document
FROM honua.features
WHERE layer_id = 72007;
