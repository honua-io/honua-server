-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Bounded, TTL-expiring read model of layers omitted from capabilities documents,
-- shared across replicas. Stores only canonical resource, protocol, scope, error class,
-- and observation/expiry timestamps — never exception messages, SQL, stack traces, or paths.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.capabilities_omissions (
    resource_id TEXT COLLATE "C" NOT NULL,
    protocol TEXT COLLATE "C" NOT NULL,
    scope TEXT COLLATE "C" NOT NULL,
    error_class TEXT NOT NULL,
    observed_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (resource_id, protocol, scope)
);

CREATE INDEX IF NOT EXISTS idx_capabilities_omissions_expires
    ON $HonuaSchema$.capabilities_omissions (expires_at);

CREATE INDEX IF NOT EXISTS idx_capabilities_omissions_observed
    ON $HonuaSchema$.capabilities_omissions (observed_at DESC);

COMMENT ON TABLE $HonuaSchema$.capabilities_omissions IS 'Bounded TTL read model of layers omitted from OGC capabilities documents, shared across server replicas. Contains only resource id, protocol, scope, error class, and timestamps.';
