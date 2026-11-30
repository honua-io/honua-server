-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

ALTER TABLE $HonuaSchema$.work_tasks ADD COLUMN IF NOT EXISTS notes TEXT;
