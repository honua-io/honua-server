-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Sampled requests by layer and caller. Servers append in batches away from the request and delete
-- rows past the retention window or the row limit. The primary key serves the window reads, the
-- pruning order and the repeat-safe insert, so the table needs no other index.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.layer_usage_samples (
    recorded_at TIMESTAMPTZ NOT NULL,
    sample_id   UUID NOT NULL,
    protocol    TEXT NOT NULL,
    operation   TEXT NOT NULL,
    service     TEXT NULL,
    layer_ids   TEXT[] NOT NULL,
    caller_id   TEXT NOT NULL,
    caller_type SMALLINT NOT NULL,
    status_code INTEGER NOT NULL,
    bytes       BIGINT NOT NULL,
    duration_ms DOUBLE PRECISION NOT NULL,
    bbox        TEXT NULL,
    PRIMARY KEY (recorded_at, sample_id)
);
