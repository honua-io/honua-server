-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

ALTER TABLE honua.ops_health_rollup_vitals
    ADD COLUMN IF NOT EXISTS error_rate_measured BOOLEAN NOT NULL DEFAULT TRUE;

COMMENT ON COLUMN honua.ops_health_rollup_vitals.error_rate_measured IS
    'FALSE when too few requests were served to measure error_rate, which is then stored as 0. Rows from servers that do not write this column count as measured.';
