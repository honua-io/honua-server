-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- TEXT keeps the published bytes that content_hash covers; JSONB would rewrite them.
ALTER TABLE $HonuaSchema$.content_publication_versions
    ADD COLUMN IF NOT EXISTS content_payload TEXT NULL;
