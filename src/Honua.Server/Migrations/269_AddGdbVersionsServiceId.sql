-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Optional service owner scope for branch versions so lifecycle operations invoked through one
-- service cannot mutate versions created through another service. Legacy rows with NULL service_id
-- retain prior behavior for backwards compatibility.
ALTER TABLE honua.gdb_versions
    ADD COLUMN IF NOT EXISTS service_id TEXT;

CREATE INDEX IF NOT EXISTS idx_gdb_versions_service_id
    ON honua.gdb_versions (LOWER(service_id))
    WHERE service_id IS NOT NULL;

COMMENT ON COLUMN honua.gdb_versions.service_id IS 'Optional owning service identifier for cross-service isolation; NULL for legacy/unscoped versions';
