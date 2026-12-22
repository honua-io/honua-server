-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Add namespaced operator grants beside legacy bare operator resource-type grants.
-- Expand-only: existing rows stay so an earlier server still reads them; this server
-- reads only the operator:-prefixed names. Roles that already hold the namespaced grant
-- keep one copy regardless of case.
--
-- Strictly operator-only operations cannot authorize data-plane access and are always
-- migrated. Operations shared with the data plane ('*', 'read', 'update', 'delete') are
-- migrated only when no data-plane service shares that name, the role holds no
-- data-plane-only operation on that name, and the role already carries positive operator
-- evidence (an operator:-prefixed grant or an operator-only operation on that name).
-- Ambiguous standalone bare grants require explicit operator confirmation under operator:.
DO $$
DECLARE
    data_services text[] := ARRAY[]::text[];
    has_legacy_services boolean := to_regclass('$HonuaSchema$.services') IS NOT NULL;
    has_v2_services boolean := to_regclass('$HonuaSchema$.metadata_v2_services_idx') IS NOT NULL;
BEGIN
    IF has_legacy_services THEN
        SELECT COALESCE(array_agg(DISTINCT lower(service_name)), ARRAY[]::text[])
        INTO data_services
        FROM $HonuaSchema$.services;
    END IF;

    IF has_v2_services THEN
        SELECT COALESCE(array_agg(DISTINCT name), ARRAY[]::text[])
        INTO data_services
        FROM (
            SELECT unnest(data_services) AS name
            UNION
            SELECT lower(name) AS name
            FROM $HonuaSchema$.metadata_v2_services_idx
        ) AS combined_services;
    END IF;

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
      AND (
        lower(legacy.operation) IN (
            'discover',
            'create',
            'execute',
            'executecustomcode',
            'executemutatingprocess',
            'promote',
            'publish',
            'rollback'
        )
        OR (
            lower(legacy.operation) IN ('*', 'read', 'update', 'delete')
            AND NOT (lower(legacy.service) = ANY (data_services))
            AND NOT EXISTS (
                SELECT 1
                FROM $HonuaSchema$.rbac_role_permissions AS data_grant
                WHERE data_grant.role_id = legacy.role_id
                  AND lower(data_grant.service) = lower(legacy.service)
                  AND lower(data_grant.operation) IN (
                      'query',
                      'insert',
                      'export',
                      'metadata',
                      'admin',
                      'approve'
                  )
            )
            AND EXISTS (
                SELECT 1
                FROM $HonuaSchema$.rbac_role_permissions AS evidence
                WHERE evidence.role_id = legacy.role_id
                  AND (
                      lower(evidence.service) = 'operator:' || lower(legacy.service)
                      OR (
                          lower(evidence.service) = lower(legacy.service)
                          AND lower(evidence.operation) IN (
                              'discover',
                              'create',
                              'execute',
                              'executecustomcode',
                              'executemutatingprocess',
                              'promote',
                              'publish',
                              'rollback'
                          )
                      )
                  )
            )
        )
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
END $$;
