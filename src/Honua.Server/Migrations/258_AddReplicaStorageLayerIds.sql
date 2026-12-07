-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- A replica names its layers by public index, and an index can later point at a different layer.
-- The storage layer of each index is kept with the replica so a sync against a reassigned index is
-- refused instead of applying the replica's edits to another table. Existing rows stay NULL.
ALTER TABLE honua.replicas
    ADD COLUMN IF NOT EXISTS storage_layer_ids INTEGER[];

COMMENT ON COLUMN honua.replicas.storage_layer_ids IS
    'Storage layer id for each entry of layer_ids at replica creation; NULL for replicas created before it was recorded';
