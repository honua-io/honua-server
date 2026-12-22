-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- When a worker that polls the job queue last announced each runtime profile it can run. The server
-- reads it to refuse work that no worker here can claim.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.job_worker_presence (
    runtime_profile TEXT COLLATE "C" PRIMARY KEY,
    last_seen_at    TIMESTAMPTZ NOT NULL
);
