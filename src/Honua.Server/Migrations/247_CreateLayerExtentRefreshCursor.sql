-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Per metadata environment, the feature-change generation up to which that environment's stored
-- layer and service extents include feature edits. Hosts that share a database but serve different
-- environments each advance their own row. An environment without a row starts at 0, so its first
-- pass also repairs extents left stale by edits made before it existed.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.layer_extent_refresh_cursor (
    environment TEXT PRIMARY KEY,
    generation  BIGINT NOT NULL
);
