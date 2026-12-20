-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- The newest change time in the compacted range. A timestamp at or after it describes the state the compacted
-- range ends in, even when no change survives near that time.
ALTER TABLE honua.feature_change_prefix
    ADD COLUMN IF NOT EXISTS compacted_through_changed_at TIMESTAMPTZ;

UPDATE honua.feature_change_prefix AS prefix
SET compacted_through_changed_at = (
    SELECT MAX(changes.changed_at)
    FROM honua.feature_changes AS changes
    WHERE changes.version_id IS NULL AND changes.generation <= prefix.compacted_through)
WHERE prefix.singleton AND prefix.compacted_through > 0 AND prefix.compacted_through_changed_at IS NULL;
