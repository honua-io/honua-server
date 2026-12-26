-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Recent server errors shared across all server instances. Servers append in batches away from the
-- request and prune rows past the retention window or row cap.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.recent_server_errors (
    recorded_at    TIMESTAMPTZ NOT NULL,
    event_id       UUID        NOT NULL,
    instance_id    TEXT        NOT NULL,
    correlation_id TEXT        NOT NULL,
    path           TEXT        NOT NULL,
    status_code    INTEGER     NOT NULL,
    message        TEXT        NOT NULL,
    error_type     TEXT        NOT NULL,
    route_template TEXT        NOT NULL,
    protocol       TEXT        NULL,
    operation      TEXT        NULL,
    service        TEXT        NULL,
    layer_ids      TEXT[]      NOT NULL,
    exception_type TEXT        NULL,
    PRIMARY KEY (recorded_at, event_id)
);

-- Slow database queries stored next to recent server errors with the request's service and layers.
-- SQL text is intentionally never stored here.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.slow_database_queries (
    recorded_at TIMESTAMPTZ      NOT NULL,
    event_id    UUID             NOT NULL,
    instance_id TEXT             NOT NULL,
    query_type  TEXT             NOT NULL,
    duration_ms DOUBLE PRECISION NOT NULL,
    row_count   INTEGER          NULL,
    protocol    TEXT             NULL,
    service     TEXT             NULL,
    layer_ids   TEXT[]           NOT NULL,
    PRIMARY KEY (recorded_at, event_id)
);
