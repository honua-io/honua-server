-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

CREATE TABLE IF NOT EXISTS $HonuaSchema$.mcp_provenance_receipts (
    receipt_id             TEXT COLLATE "C" PRIMARY KEY CHECK (length(receipt_id) BETWEEN 1 AND 256),
    tenant_id              TEXT COLLATE "C" NOT NULL,
    actor_id               TEXT COLLATE "C" NOT NULL CHECK (length(actor_id) > 0),
    tool_name              TEXT NOT NULL CHECK (length(tool_name) > 0),
    candidate_digest       TEXT NOT NULL,
    result_digest          TEXT NOT NULL,
    rls_policy_fingerprint TEXT NULL,
    envelope               JSON NOT NULL,
    created_at             TIMESTAMPTZ NOT NULL,
    expires_at             TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_mcp_provenance_receipts_expires
    ON $HonuaSchema$.mcp_provenance_receipts (expires_at);

COMMENT ON TABLE $HonuaSchema$.mcp_provenance_receipts IS 'Caller-scoped MCP answer provenance receipts shared across server instances until TTL expiry.';
