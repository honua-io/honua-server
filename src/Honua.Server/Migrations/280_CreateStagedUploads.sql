-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Resumable uploads that publish one immutable staged artifact for raster and scene jobs.
-- File bytes live in the content store; these rows decide which parts and artifacts exist.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.staged_upload_sessions (
    session_id UUID PRIMARY KEY,
    owner_id TEXT COLLATE "C" NOT NULL CHECK (octet_length(owner_id) BETWEEN 1 AND 256),
    idempotency_key TEXT COLLATE "C" NOT NULL CHECK (octet_length(idempotency_key) BETWEEN 1 AND 256),
    request_sha256 BYTEA NOT NULL CHECK (octet_length(request_sha256) = 32),
    file_name TEXT NOT NULL CHECK (octet_length(file_name) BETWEEN 1 AND 1024),
    media_type TEXT NOT NULL CHECK (octet_length(media_type) BETWEEN 1 AND 127),
    size_bytes BIGINT NOT NULL CHECK (size_bytes > 0),
    content_sha256 BYTEA NOT NULL CHECK (octet_length(content_sha256) = 32),
    part_size_bytes INTEGER NOT NULL CHECK (part_size_bytes > 0),
    state TEXT COLLATE "C" NOT NULL DEFAULT 'uploading'
        CHECK (state IN ('uploading', 'completed', 'aborted', 'expired')),
    content_key TEXT COLLATE "C",
    cleanup_pending BOOLEAN NOT NULL DEFAULT FALSE,
    cleanup_attempted_at TIMESTAMPTZ,
    created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    completed_at TIMESTAMPTZ,
    expires_at TIMESTAMPTZ NOT NULL CHECK (expires_at > created_at),
    purge_after TIMESTAMPTZ,
    UNIQUE (owner_id, idempotency_key),
    CHECK (state <> 'completed' OR (content_key IS NOT NULL AND completed_at IS NOT NULL)),
    CHECK ((state IN ('aborted', 'expired')) = (purge_after IS NOT NULL))
);

CREATE INDEX IF NOT EXISTS idx_staged_upload_sessions_expiry
    ON $HonuaSchema$.staged_upload_sessions (expires_at) WHERE state IN ('uploading', 'completed');

CREATE INDEX IF NOT EXISTS idx_staged_upload_sessions_cleanup
    ON $HonuaSchema$.staged_upload_sessions (cleanup_attempted_at NULLS FIRST, expires_at) WHERE cleanup_pending;

CREATE INDEX IF NOT EXISTS idx_staged_upload_sessions_purge
    ON $HonuaSchema$.staged_upload_sessions (purge_after) WHERE purge_after IS NOT NULL;

CREATE TABLE IF NOT EXISTS $HonuaSchema$.staged_upload_parts (
    session_id UUID NOT NULL REFERENCES $HonuaSchema$.staged_upload_sessions(session_id) ON DELETE CASCADE,
    part_number INTEGER NOT NULL CHECK (part_number > 0),
    size_bytes BIGINT NOT NULL CHECK (size_bytes > 0),
    content_sha256 BYTEA NOT NULL CHECK (octet_length(content_sha256) = 32),
    storage_key TEXT COLLATE "C" NOT NULL CHECK (octet_length(storage_key) BETWEEN 1 AND 256),
    PRIMARY KEY (session_id, part_number)
);

-- An artifact with a live lease is not reclaimed, even after it expires.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.staged_artifact_leases (
    session_id UUID NOT NULL REFERENCES $HonuaSchema$.staged_upload_sessions(session_id) ON DELETE CASCADE,
    holder_id TEXT COLLATE "C" NOT NULL CHECK (octet_length(holder_id) BETWEEN 1 AND 256),
    expires_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (session_id, holder_id)
);

CREATE INDEX IF NOT EXISTS idx_staged_artifact_leases_expiry
    ON $HonuaSchema$.staged_artifact_leases (expires_at);
