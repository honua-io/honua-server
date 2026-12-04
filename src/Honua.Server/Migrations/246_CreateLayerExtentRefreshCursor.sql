-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- The feature-change generation up to which stored layer and service extents include feature edits.
-- One row, shared by every server task; the task that holds the refresh lock advances it.
-- It starts at 0, so the first pass also repairs extents left stale by edits made before it existed.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.layer_extent_refresh_cursor (
    singleton  BOOLEAN PRIMARY KEY DEFAULT TRUE CHECK (singleton),
    generation BIGINT NOT NULL DEFAULT 0
);

INSERT INTO $HonuaSchema$.layer_extent_refresh_cursor (singleton, generation)
VALUES (TRUE, 0)
ON CONFLICT (singleton) DO NOTHING;
