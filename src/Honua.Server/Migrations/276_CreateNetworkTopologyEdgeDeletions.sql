-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- honua:compatibility-review reason=Adds one table and one nullable column and only relaxes two foreign keys; every writer already checks restriction edge references inside its own transaction, so no running version depends on them.

-- A draft topology generation holds every edge of the network it was allocated from, but stores only the
-- edges its edits add, change or delete.
CREATE TABLE IF NOT EXISTS honua.network_topology_edge_deletions (
    dataset_id  TEXT    NOT NULL,
    generation  BIGINT  NOT NULL,
    edge_id     TEXT    NOT NULL,
    CONSTRAINT network_topology_edge_deletions_pk
        PRIMARY KEY (dataset_id, generation, edge_id),
    CONSTRAINT network_topology_edge_deletions_generation_fk
        FOREIGN KEY (dataset_id, generation)
        REFERENCES honua.network_topology_generations (dataset_id, generation)
        ON DELETE CASCADE
);

-- A turn restriction can name an edge that exists only in the network the draft was allocated from. The edit
-- store checks every reference while it holds the generation's row lock.
ALTER TABLE honua.network_topology_restriction_edits
    DROP CONSTRAINT IF EXISTS network_topology_restriction_edits_from_edge_fk,
    DROP CONSTRAINT IF EXISTS network_topology_restriction_edits_to_edge_fk;

-- The active generation a draft was allocated from. Promotion accepts a candidate only while its base is still active.
ALTER TABLE honua.network_topology_generations
    ADD COLUMN IF NOT EXISTS base_generation BIGINT;
