-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

ALTER TABLE $HonuaSchema$.workflow_runs
    ADD COLUMN IF NOT EXISTS record_version BIGINT NOT NULL DEFAULT 0
        CONSTRAINT workflow_runs_record_version_nonnegative CHECK (record_version >= 0);
