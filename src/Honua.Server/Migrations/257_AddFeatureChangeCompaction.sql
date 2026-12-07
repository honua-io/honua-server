-- Copyright (c) Honua. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Migration: 257_AddFeatureChangeCompaction.sql
-- Description: Records the highest generation compacted in honua.feature_changes so replica sync
--              can answer stale pre-compaction cursors with a full resync instead of a partial delta.
-- Dependencies: Requires honua.feature_change_prefix (migration 214).

ALTER TABLE honua.feature_change_prefix
    ADD COLUMN IF NOT EXISTS compacted_through BIGINT NOT NULL DEFAULT 0;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'feature_change_prefix_compacted_through_nonnegative'
          AND conrelid = 'honua.feature_change_prefix'::regclass
    ) THEN
        ALTER TABLE honua.feature_change_prefix
            ADD CONSTRAINT feature_change_prefix_compacted_through_nonnegative
            CHECK (compacted_through >= 0);
    END IF;
END
$$;
