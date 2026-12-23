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
    unserved_since   TIMESTAMPTZ,
    reclaim_claimed_at TIMESTAMPTZ,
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

-- The reclaim sweep looks rows up by the storage they name, and so does the registry guard below.
CREATE INDEX IF NOT EXISTS ix_scene_job_ledger_storage_prefix
    ON honua.scene_job_ledger (storage_prefix)
    WHERE storage_prefix IS NOT NULL;

-- Once the reclaim sweep claims a job's storage it deletes the objects, so no scene may name that
-- storage again; a scene that names it before the claim restarts its grace. The sweep claims under the same advisory lock, and each statement of this volatile
-- function reads with a fresh snapshot, so a claim and a registration cannot both succeed.
CREATE OR REPLACE FUNCTION honua.refuse_reclaimed_scene_storage()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    IF NEW.asset_storage_prefix IS NULL
        OR (TG_OP = 'UPDATE'
            AND NEW.asset_storage_prefix IS NOT DISTINCT FROM OLD.asset_storage_prefix
            AND NEW.status IS DISTINCT FROM 'active') THEN
        RETURN NEW;
    END IF;

    PERFORM pg_advisory_xact_lock(hashtextextended('honua.scene_storage:' || NEW.asset_storage_prefix, 0));
    IF EXISTS (
        SELECT 1 FROM honua.scene_job_ledger
        WHERE storage_prefix = NEW.asset_storage_prefix AND reclaim_claimed_at IS NOT NULL) THEN
        RAISE EXCEPTION 'scene storage has been reclaimed' USING ERRCODE = 'HS409';
    END IF;

    -- The storage is served again, so its grace restarts when it next stops being served.
    UPDATE honua.scene_job_ledger SET unserved_since = NULL
    WHERE storage_prefix = NEW.asset_storage_prefix AND unserved_since IS NOT NULL;

    RETURN NEW;
END;
$$;

CREATE OR REPLACE TRIGGER scene_datasets_refuse_reclaimed_storage BEFORE INSERT OR UPDATE
    ON honua.scene_datasets FOR EACH ROW
    EXECUTE FUNCTION honua.refuse_reclaimed_scene_storage();

COMMENT ON TABLE honua.scene_job_ledger IS 'Admitted scene job attempts and the output each one stored.';
COMMENT ON COLUMN honua.scene_job_ledger.dataset_id IS 'Minted at admission; equals scene_datasets.dataset_id once the scene is registered.';
COMMENT ON COLUMN honua.scene_job_ledger.lease_expires_at IS 'An unclosed job holds deployment capacity only until this time.';
COMMENT ON COLUMN honua.scene_job_ledger.reclaimed_at IS 'Set when none of the reserved output is left in storage.';
COMMENT ON COLUMN honua.scene_job_ledger.unserved_since IS 'When the sweep first saw that no scene can serve the stored output; the grace period starts here.';
COMMENT ON COLUMN honua.scene_job_ledger.reclaim_claimed_at IS 'Set before the stored output is deleted; from then on no scene may name it.';
