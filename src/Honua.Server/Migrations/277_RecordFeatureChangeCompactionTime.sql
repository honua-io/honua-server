-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- The newest change time in the compacted range. A timestamp at or after it describes the state the compacted
-- range ends in, even when no change survives near that time. History compacted before this column existed
-- leaves it unknown: the surviving rows cannot tell when the dropped changes happened, so the next compaction
-- records it.
ALTER TABLE honua.feature_change_prefix
    ADD COLUMN IF NOT EXISTS compacted_through_changed_at TIMESTAMPTZ;
