-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- The jobs whose replaces or creates most recently committed into the Dataset, each written in the same
-- transaction as its data. A server that reports a stopped job reads them to say whether that job's data
-- change was committed, even when later imports committed after it.
ALTER TABLE $HonuaSchema$.imported_dataset_spatial_metadata
    ADD COLUMN IF NOT EXISTS committed_job_ids text[] NOT NULL DEFAULT '{}';
