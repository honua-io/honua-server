-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- A layer published from a customer table records here, once, that a read found the table out of step with
-- the publication. A refresh that resyncs the layer's schema deletes the row. The table is operational state,
-- not configuration, and advances no configuration generation. Layer ids come from a sequence and are never
-- reused, so a row left by a deleted layer is never read.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.layer_source_changes (
    layer_id        INT PRIMARY KEY,
    changed_columns TEXT[] NOT NULL,
    source_missing  BOOLEAN NOT NULL,
    detected_at     TIMESTAMPTZ NOT NULL DEFAULT now()
);

COMMENT ON TABLE $HonuaSchema$.layer_source_changes IS 'Source tables found changed after their layer was published.';
