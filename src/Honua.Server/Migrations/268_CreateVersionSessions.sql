-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Durable multi-replica read/edit sessions for branch versioning (VMS startReading/startEditing/
-- stopReading/stopEditing/purgeLock). Ephemeral per-request maintenance locks continue to use
-- IVersionLock / LeaseVersionLock; this table holds client-spanning session locks that survive
-- process restarts and stay visible across replicas.
CREATE TABLE IF NOT EXISTS honua.version_sessions (
    session_id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    version_id UUID NOT NULL REFERENCES honua.gdb_versions(version_id) ON DELETE CASCADE,
    mode SMALLINT NOT NULL,
    owner TEXT NOT NULL,
    acquired_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    last_heartbeat_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    expires_at TIMESTAMPTZ NOT NULL,
    moment BIGINT NOT NULL DEFAULT 0,
    CONSTRAINT version_sessions_valid_mode CHECK (mode IN (0, 1)),
    CONSTRAINT version_sessions_valid_owner CHECK (LENGTH(owner) > 0)
);

CREATE INDEX IF NOT EXISTS idx_version_sessions_version_mode_expires
    ON honua.version_sessions (version_id, mode, expires_at);

COMMENT ON TABLE honua.version_sessions IS 'Durable branch-version read/edit sessions; inert for DEFAULT';
COMMENT ON COLUMN honua.version_sessions.session_id IS 'Unique session token identifier';
COMMENT ON COLUMN honua.version_sessions.version_id IS 'Target branch version (honua.gdb_versions)';
COMMENT ON COLUMN honua.version_sessions.mode IS 'Session mode: 0=read, 1=edit';
COMMENT ON COLUMN honua.version_sessions.owner IS 'Authenticated caller identity holding the session';
COMMENT ON COLUMN honua.version_sessions.acquired_at IS 'Timestamp when the session was opened';
COMMENT ON COLUMN honua.version_sessions.last_heartbeat_at IS 'Timestamp of the most recent renewal/heartbeat';
COMMENT ON COLUMN honua.version_sessions.expires_at IS 'Server-clock expiration timestamp for automatic stale-lock cleanup';
COMMENT ON COLUMN honua.version_sessions.moment IS 'Branch generation snapshot cursor captured when the session opened';
