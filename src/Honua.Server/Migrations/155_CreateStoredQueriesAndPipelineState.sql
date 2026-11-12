-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- WFS stored queries and pipeline state (ADR-0082 rows A10 and A12 to A14). Schedule and trigger
-- fire claims are rows in leases.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.wfs_stored_queries (
    scope      TEXT COLLATE "C" NOT NULL,
    query_id   TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    definition JSON NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS idx_wfs_stored_queries_scope_query
    ON $HonuaSchema$.wfs_stored_queries (scope, lower(query_id));

CREATE TABLE IF NOT EXISTS $HonuaSchema$.workflow_definitions (
    workflow_id TEXT COLLATE "C" PRIMARY KEY CHECK (length(workflow_id) BETWEEN 1 AND 512),
    name        TEXT COLLATE "C" NOT NULL,
    record      JSON NOT NULL
);

-- position compares byte by byte, so a writer encodes it to sort in stream order.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.stream_cursors (
    cursor_key TEXT COLLATE "C" PRIMARY KEY,
    position   TEXT COLLATE "C" NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS $HonuaSchema$.workflow_runs (
    run_id      TEXT COLLATE "C" PRIMARY KEY CHECK (length(run_id) BETWEEN 1 AND 512),
    workflow_id TEXT COLLATE "C" NOT NULL,
    active      BOOLEAN NOT NULL,
    created_at  TIMESTAMPTZ NOT NULL,
    expires_at  TIMESTAMPTZ NOT NULL,
    record      JSON NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_workflow_runs_active
    ON $HonuaSchema$.workflow_runs (created_at) WHERE active;
CREATE INDEX IF NOT EXISTS idx_workflow_runs_workflow
    ON $HonuaSchema$.workflow_runs (workflow_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_workflow_runs_expired
    ON $HonuaSchema$.workflow_runs (expires_at) WHERE NOT active;

-- value_ticks is the value as UTC ticks when it is a timestamp, which is what the monotonic merge compares.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.source_watermarks (
    pipeline_id TEXT COLLATE "C" NOT NULL,
    source_id   TEXT COLLATE "C" NOT NULL,
    kind        TEXT NOT NULL,
    value       TEXT,
    value_ticks BIGINT,
    updated_at  TIMESTAMPTZ,
    PRIMARY KEY (pipeline_id, source_id)
);

COMMENT ON TABLE $HonuaSchema$.wfs_stored_queries IS 'WFS managed stored queries; an id is unique per scope ignoring case.';
COMMENT ON TABLE $HonuaSchema$.workflow_definitions IS 'Pipeline definitions; never swept.';
COMMENT ON TABLE $HonuaSchema$.stream_cursors IS 'Forward-only stream positions: schedule, trigger and delivery cursors.';
COMMENT ON TABLE $HonuaSchema$.workflow_runs IS 'Pipeline runs; a run is swept only after it is complete and expires_at passes.';
COMMENT ON TABLE $HonuaSchema$.source_watermarks IS 'Per pipeline and source high-water marks for incremental extract.';
