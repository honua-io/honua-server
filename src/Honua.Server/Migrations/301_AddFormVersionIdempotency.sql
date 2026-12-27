-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Idempotency columns for admin form draft creation, XLSForm import, and version reopen (#12321).
-- Stored directly on the created version row so creation and idempotency commit atomically.
ALTER TABLE honua.form_package_versions
    ADD COLUMN IF NOT EXISTS idempotency_scope TEXT,
    ADD COLUMN IF NOT EXISTS idempotency_actor_hash TEXT,
    ADD COLUMN IF NOT EXISTS idempotency_key TEXT,
    ADD COLUMN IF NOT EXISTS idempotency_request_hash TEXT;

CREATE UNIQUE INDEX IF NOT EXISTS ux_form_package_versions_idempotency
    ON honua.form_package_versions(idempotency_scope, idempotency_actor_hash, idempotency_key)
    WHERE idempotency_key IS NOT NULL;
