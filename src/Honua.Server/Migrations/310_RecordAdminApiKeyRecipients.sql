-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Expand-only: a nullable column that older readers never select.
ALTER TABLE $HonuaSchema$.admin_api_keys
    ADD COLUMN IF NOT EXISTS issued_to TEXT[];

COMMENT ON COLUMN $HonuaSchema$.admin_api_keys.issued_to IS
    'Canonical actor ids of the people who created or rotated the key; NULL = not known';
