-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- A layer published from a connection to another database keeps its catalog rows here, in the
-- metadata database, and names the connection it reads. Layers over tables in this database
-- (imports, managed copies) leave it NULL. Layer ids come from this database's one sequence.
ALTER TABLE $HonuaSchema$.layers
    ADD COLUMN IF NOT EXISTS source_connection_id UUID;

COMMENT ON COLUMN $HonuaSchema$.layers.source_connection_id IS
    'Data connection whose database holds the source table; NULL when the table is in this database';

CREATE INDEX IF NOT EXISTS idx_layers_source_connection_table
    ON $HonuaSchema$.layers (source_connection_id, table_schema, table_name);
