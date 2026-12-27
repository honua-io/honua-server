-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Additive expand migration for scene lifecycle metadata and durable async scene jobs.
-- Partial unique indexes for inactive slug/name reuse and CHECK constraints on existing
-- serving_format/content_kind columns require a contract-step migration after this
-- release is recorded in eng/schema/released-schemas.v1.json (ADR-0093).

ALTER TABLE honua.scene_datasets
    ADD COLUMN IF NOT EXISTS source_layer_id TEXT;

COMMENT ON COLUMN honua.scene_datasets.source_layer_id IS
    'Optional identifier of the source feature layer used to generate this scene.';

CREATE TABLE IF NOT EXISTS honua.scene_jobs (
    job_id            VARCHAR(64) PRIMARY KEY,
    source_kind       VARCHAR(32) NOT NULL,
    status            VARCHAR(32) NOT NULL,
    scene_id          VARCHAR(64),
    display_name      VARCHAR(128),
    source_reference  TEXT,
    base_url          TEXT NOT NULL,
    schema_name       VARCHAR(128),
    owner_instance_id VARCHAR(128),
    tile_count        INTEGER,
    file_count        INTEGER,
    byte_size         BIGINT,
    warnings          TEXT[] NOT NULL DEFAULT '{}',
    error_code        VARCHAR(64),
    error_message     TEXT,
    limit_name        VARCHAR(64),
    limit_scope       VARCHAR(32),
    limit_maximum     BIGINT,
    limit_requested   BIGINT,
    cancel_requested  BOOLEAN NOT NULL DEFAULT FALSE,
    created_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    started_at        TIMESTAMPTZ,
    completed_at      TIMESTAMPTZ,
    updated_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT scene_jobs_status_known CHECK (
        status IN ('queued', 'running', 'succeeded', 'failed', 'cancelled')
    ),
    CONSTRAINT scene_jobs_source_kind_known CHECK (
        source_kind IN ('feature_layer', 'archive', 'model', 'citygml', 'pointcloud', 'copc')
    ),
    CONSTRAINT scene_jobs_counts_not_negative CHECK (
        (tile_count IS NULL OR tile_count >= 0)
        AND (file_count IS NULL OR file_count >= 0)
        AND (byte_size IS NULL OR byte_size >= 0)
    )
);

CREATE INDEX IF NOT EXISTS ix_scene_jobs_created_at
    ON honua.scene_jobs (created_at DESC);

CREATE INDEX IF NOT EXISTS ix_scene_jobs_scene_created_at
    ON honua.scene_jobs (scene_id, created_at DESC)
    WHERE scene_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_scene_jobs_active_status
    ON honua.scene_jobs (status, updated_at)
    WHERE status IN ('queued', 'running');

COMMENT ON TABLE honua.scene_jobs IS
    'Durable async scene generation and ingest job status visible across replicas and restarts.';
