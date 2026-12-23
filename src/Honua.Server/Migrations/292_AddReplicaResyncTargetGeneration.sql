-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

ALTER TABLE honua.replicas
    ADD COLUMN IF NOT EXISTS resync_target_generation BIGINT;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'replicas_resync_target_generation_nonnegative'
          AND conrelid = 'honua.replicas'::regclass
    ) THEN
        ALTER TABLE honua.replicas
            ADD CONSTRAINT replicas_resync_target_generation_nonnegative
            CHECK (resync_target_generation IS NULL OR resync_target_generation >= 0);
    END IF;
END
$$;

COMMENT ON COLUMN honua.replicas.resync_target_generation IS
    'Target generation that an in-progress full resync or initial windowed download must pass before compaction restarts or own edits are excluded; NULL when idle.';
