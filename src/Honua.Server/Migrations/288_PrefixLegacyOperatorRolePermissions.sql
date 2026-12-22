-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Add namespaced operator grants beside any bare legacy operator resource-type grants.
-- Expand-only: existing rows stay so an earlier server still reads them; this server
-- reads only the operator:-prefixed names. Roles that already hold the namespaced grant
-- keep one copy regardless of case.
INSERT INTO $HonuaSchema$.rbac_role_permissions (role_id, service, layer, operation)
SELECT DISTINCT ON (legacy.role_id, lower(legacy.service), legacy.layer, lower(legacy.operation))
    legacy.role_id,
    'operator:' || lower(legacy.service),
    legacy.layer,
    legacy.operation
FROM $HonuaSchema$.rbac_role_permissions AS legacy
WHERE lower(legacy.service) IN (
    'catalog',
    'workspace',
    'process',
    'package',
    'deployment',
    'job',
    'publishedservice'
)
  AND lower(legacy.operation) IN (
    '*',
    'discover',
    'read',
    'create',
    'execute',
    'executecustomcode',
    'executemutatingprocess',
    'promote',
    'publish',
    'rollback',
    'update',
    'delete'
)
  AND NOT EXISTS (
    SELECT 1
    FROM $HonuaSchema$.rbac_role_permissions AS existing
    WHERE existing.role_id = legacy.role_id
      AND lower(existing.service) = 'operator:' || lower(legacy.service)
      AND existing.layer = legacy.layer
      AND lower(existing.operation) = lower(legacy.operation)
)
ORDER BY
    legacy.role_id,
    lower(legacy.service),
    legacy.layer,
    lower(legacy.operation),
    legacy.service COLLATE "C",
    legacy.operation COLLATE "C"
ON CONFLICT (role_id, service, layer, operation) DO NOTHING;
