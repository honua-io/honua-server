-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Task-scoped staged photos claimed atomically when an asset work request is created.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.work_task_request_photos (
    photo_id        UUID PRIMARY KEY,
    task_id         UUID NOT NULL,
    owner_subject   TEXT NOT NULL,
    service_id      TEXT NOT NULL,
    profile_id      UUID NOT NULL REFERENCES $HonuaSchema$.asset_profiles (profile_id),
    asset_id        TEXT NOT NULL,
    filename        TEXT NOT NULL,
    content_type    TEXT NOT NULL,
    size_bytes      BIGINT NOT NULL CHECK (size_bytes > 0),
    sha256          TEXT NOT NULL CHECK (length(sha256) = 64 AND sha256 ~ '^[0-9a-f]{64}$'),
    blob_key        TEXT NOT NULL UNIQUE,
    status          TEXT NOT NULL CHECK (status IN ('pending', 'ready', 'claimed', 'expired')),
    expires_at      TIMESTAMPTZ NOT NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT now(),
    cleanup_after   TIMESTAMPTZ NOT NULL DEFAULT now(),
    cleaned_at      TIMESTAMPTZ,
    claimed_task_id UUID REFERENCES $HonuaSchema$.work_tasks (task_id),
    claimed_at      TIMESTAMPTZ,
    claim_order     INTEGER CHECK (claim_order IS NULL OR claim_order >= 0),
    CONSTRAINT work_task_request_photos_claim_state
        CHECK ((status = 'claimed') = (claimed_task_id IS NOT NULL)
            AND (status = 'claimed') = (claimed_at IS NOT NULL)
            AND (status = 'claimed') = (claim_order IS NOT NULL)
            AND (claimed_task_id IS NULL OR claimed_task_id = task_id)),
    CONSTRAINT work_task_request_photos_profile_service
        FOREIGN KEY (profile_id, service_id) REFERENCES $HonuaSchema$.asset_profiles (profile_id, service_id)
);

CREATE INDEX IF NOT EXISTS idx_work_task_request_photos_task
    ON $HonuaSchema$.work_task_request_photos (task_id, claim_order, photo_id);

CREATE INDEX IF NOT EXISTS idx_work_task_request_photos_owner_active
    ON $HonuaSchema$.work_task_request_photos (owner_subject, expires_at)
    WHERE status IN ('pending', 'ready');

CREATE INDEX IF NOT EXISTS idx_work_task_request_photos_cleanup
    ON $HonuaSchema$.work_task_request_photos (cleanup_after)
    WHERE status <> 'claimed' AND cleaned_at IS NULL;

CREATE OR REPLACE FUNCTION $HonuaSchema$.protect_work_task_request_photo()
RETURNS trigger AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'Request photo cleanup retains its upload tombstone' USING ERRCODE = 'restrict_violation';
    END IF;
    IF OLD.status = 'claimed'
        OR OLD.cleaned_at IS NOT NULL
        OR (to_jsonb(NEW) - ARRAY['status', 'claimed_task_id', 'claimed_at', 'claim_order', 'cleanup_after', 'cleaned_at'])
            IS DISTINCT FROM (to_jsonb(OLD) - ARRAY['status', 'claimed_task_id', 'claimed_at', 'claim_order', 'cleanup_after', 'cleaned_at'])
        OR (NEW.cleaned_at IS NOT NULL AND NEW.status <> 'expired')
        OR NOT (NEW.status = OLD.status
            OR (OLD.status = 'pending' AND NEW.status IN ('ready', 'expired'))
            OR (OLD.status = 'ready' AND NEW.status IN ('claimed', 'expired'))) THEN
        RAISE EXCEPTION 'Request photo identity and claimed evidence are immutable' USING ERRCODE = 'restrict_violation';
    END IF;
    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

CREATE OR REPLACE TRIGGER trg_work_task_request_photos_retention
    BEFORE UPDATE OR DELETE ON $HonuaSchema$.work_task_request_photos
    FOR EACH ROW EXECUTE FUNCTION $HonuaSchema$.protect_work_task_request_photo();

CREATE OR REPLACE TRIGGER trg_work_task_request_photos_no_truncate
    BEFORE TRUNCATE ON $HonuaSchema$.work_task_request_photos
    FOR EACH STATEMENT EXECUTE FUNCTION $HonuaSchema$.reject_append_only_mutation();
