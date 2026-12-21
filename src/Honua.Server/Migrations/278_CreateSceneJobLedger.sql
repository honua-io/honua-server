-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- One row per admitted scene job attempt. Deployment totals are derived by joining these rows to
-- honua.scene_datasets, so no counter exists that a replay, a crash or a failover could double.
CREATE TABLE IF NOT EXISTS honua.scene_job_ledger (
    job_id           UUID PRIMARY KEY,
    dataset_id       UUID NOT NULL,
    source_kind      VARCHAR(16) NOT NULL,
    source_bytes     BIGINT NOT NULL,
    output_bytes     BIGINT,
    output_objects   INTEGER,
    asset_root       TEXT,
    storage_prefix   TEXT,
    admitted_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    lease_expires_at TIMESTAMPTZ NOT NULL,
    closed_at        TIMESTAMPTZ,
    outcome          VARCHAR(16),
    run_ms           BIGINT,
    reclaimed_at     TIMESTAMPTZ,
    CONSTRAINT scene_job_ledger_dataset_unique UNIQUE (dataset_id),
    CONSTRAINT scene_job_ledger_source_kind_known CHECK (
        source_kind IN ('feature_layer', 'archive', 'model', 'citygml', 'pointcloud', 'copc')
    ),
    CONSTRAINT scene_job_ledger_outcome_known CHECK (
        outcome IN ('published', 'failed', 'limit_exceeded', 'cancelled')
    ),
    CONSTRAINT scene_job_ledger_amounts_not_negative CHECK (
        source_bytes >= 0 AND output_bytes >= 0 AND output_objects >= 0 AND run_ms >= 0
    ),
    CONSTRAINT scene_job_ledger_closed_with_outcome CHECK ((closed_at IS NULL) = (outcome IS NULL))
);

-- Admission sums the open jobs whose lease has not expired; closed rows are the bulk of the table.
CREATE INDEX IF NOT EXISTS ix_scene_job_ledger_open_lease
    ON honua.scene_job_ledger (lease_expires_at)
    WHERE closed_at IS NULL;

COMMENT ON TABLE honua.scene_job_ledger IS 'Admitted scene job attempts and the output each one stored.';
COMMENT ON COLUMN honua.scene_job_ledger.dataset_id IS 'Minted at admission; equals scene_datasets.dataset_id once the scene is registered.';
COMMENT ON COLUMN honua.scene_job_ledger.lease_expires_at IS 'An unclosed job holds deployment capacity only until this time.';
COMMENT ON COLUMN honua.scene_job_ledger.reclaimed_at IS 'Set when none of the reserved output is left in storage.';
