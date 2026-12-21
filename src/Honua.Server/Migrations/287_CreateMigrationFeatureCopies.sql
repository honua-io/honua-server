-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Records which source table filled each table the migration apply path copied, so a later
-- apply reuses a copy only when it came from the same source.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.migration_feature_copies (
    target_schema TEXT COLLATE "C" NOT NULL,
    target_table TEXT COLLATE "C" NOT NULL,
    source_schema TEXT COLLATE "C" NOT NULL,
    source_table TEXT COLLATE "C" NOT NULL,
    copied_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (target_schema, target_table)
);
