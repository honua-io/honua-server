-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

CREATE TABLE IF NOT EXISTS $HonuaSchema$.audit_dead_letters (
    id UUID PRIMARY KEY,
    sink_type TEXT NOT NULL,
    error TEXT NOT NULL,
    failed_at TIMESTAMPTZ NOT NULL,
    events JSONB NOT NULL CHECK (jsonb_typeof(events) = 'array')
);

CREATE INDEX IF NOT EXISTS idx_audit_dead_letters_failed_at
    ON $HonuaSchema$.audit_dead_letters (failed_at, id);
