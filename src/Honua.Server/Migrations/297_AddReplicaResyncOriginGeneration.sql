-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

ALTER TABLE honua.replicas
    ADD COLUMN IF NOT EXISTS resync_origin_generation BIGINT
        CONSTRAINT replicas_resync_origin_generation_positive CHECK (resync_origin_generation > 0);

COMMENT ON COLUMN honua.replicas.resync_origin_generation IS
    'Generation the client held when the full resync in progress started. A request from the same generation repeats that start; NULL when no start can be repeated.';
