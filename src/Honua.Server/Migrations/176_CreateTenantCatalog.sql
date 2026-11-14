-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

CREATE TABLE IF NOT EXISTS $HonuaSchema$.tenant_catalog (
    tenant_key TEXT COLLATE "C" PRIMARY KEY,
    creation_id UUID NOT NULL,
    body JSONB NOT NULL
);
