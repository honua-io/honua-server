-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Shared embed analytics events across every server task.
-- Analytics events are telemetry, not configuration, and advance no configuration generation.
-- The shared-state retention sweep deletes events older than 90 days through the occurred_at index.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.embed_analytics_events (
    id             BIGSERIAL PRIMARY KEY,
    event_type     SMALLINT NOT NULL,
    key_id         UUID NULL,
    integration_id TEXT NULL,
    tenant_id      TEXT NULL,
    origin         TEXT NULL,
    service_id     TEXT NULL,
    layer_id       TEXT NULL,
    deny_reason    SMALLINT NULL,
    occurred_at    TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_embed_analytics_events_occurred_at
    ON $HonuaSchema$.embed_analytics_events (occurred_at DESC);

CREATE INDEX IF NOT EXISTS idx_embed_analytics_events_event_type_occurred_at
    ON $HonuaSchema$.embed_analytics_events (event_type, occurred_at DESC);

COMMENT ON TABLE $HonuaSchema$.embed_analytics_events IS 'Redacted embed analytics events shared across all server tasks.';
