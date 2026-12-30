-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- One row for each layer copy that has committed but whose layer is not in the catalog yet. The copy
-- transaction writes it and the catalog transaction deletes it, so a row that stays behind names feature
-- rows that no layer will ever own.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.unpublished_layer_copies (
    layer_id        INTEGER     PRIMARY KEY,
    features_schema TEXT        NOT NULL,
    global_id_field TEXT        NULL,
    view_schema     TEXT        NULL,
    view_name       TEXT        NULL,
    copied_at       TIMESTAMPTZ NOT NULL,
    claimed_at      TIMESTAMPTZ NULL
);
