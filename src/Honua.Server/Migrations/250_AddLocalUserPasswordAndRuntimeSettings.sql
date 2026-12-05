-- Copyright (c) Honua. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Local user password hashes + durable runtime CORS & server settings.
-- Idempotent so re-runs and custom schemas ($HonuaSchema$) are always safe.

CREATE SCHEMA IF NOT EXISTS $HonuaSchema$;

ALTER TABLE $HonuaSchema$.managed_users
    ADD COLUMN IF NOT EXISTS password_hash TEXT;

CREATE TABLE IF NOT EXISTS $HonuaSchema$.runtime_cors_settings (
    id                        VARCHAR(64)  PRIMARY KEY,
    allowed_origins           TEXT[]       NOT NULL DEFAULT ARRAY[]::TEXT[],
    allow_credentials         BOOLEAN      NOT NULL DEFAULT FALSE,
    preflight_max_age_minutes INTEGER      NOT NULL DEFAULT 10,
    updated_at                TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_by                VARCHAR(256)
);

CREATE TABLE IF NOT EXISTS $HonuaSchema$.runtime_server_settings (
    id                       VARCHAR(64)  PRIMARY KEY,
    public_catalog_enabled   BOOLEAN      NOT NULL DEFAULT TRUE,
    default_max_record_count INTEGER      NOT NULL DEFAULT 2000,
    default_basemap_url      TEXT,
    mapbox_token             TEXT,
    updated_at               TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_by               VARCHAR(256)
);
