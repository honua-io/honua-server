-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Records the Studio package's current version at the time a draft was opened so reopening an older
-- version can preserve BaseVersionId provenance while still detecting concurrent saves made later.
ALTER TABLE $HonuaSchema$.studio_package_drafts
    ADD COLUMN IF NOT EXISTS expected_current_version_id UUID NULL;
