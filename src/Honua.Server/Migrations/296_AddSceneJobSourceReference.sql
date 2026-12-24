-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

ALTER TABLE honua.scene_job_ledger
    ADD COLUMN IF NOT EXISTS source_reference TEXT;

COMMENT ON COLUMN honua.scene_job_ledger.source_reference IS
    'Opaque reference of the staged upload the job reads; NULL when the file came with the request.';
