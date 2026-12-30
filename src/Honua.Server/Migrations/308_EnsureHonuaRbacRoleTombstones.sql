-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Ensure the resident honua.rbac_roles table has the soft-delete tombstone column and active-name index
-- on custom-schema databases where the earlier tombstone migration ran against an absent configured schema.
DO $$
BEGIN
    IF to_regclass('honua.rbac_roles') IS NULL THEN
        RETURN;
    END IF;

    ALTER TABLE honua.rbac_roles
        ADD COLUMN IF NOT EXISTS deleted_at TIMESTAMPTZ;

    CREATE INDEX IF NOT EXISTS idx_rbac_roles_active_name
        ON honua.rbac_roles (name)
        WHERE deleted_at IS NULL;

    COMMENT ON COLUMN honua.rbac_roles.deleted_at IS
        'Soft-delete tombstone. The row and globally unique name remain reserved so name-based memberships cannot reattach.';
END
$$;
