-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Serves the newest trunk generation of one layer, which every advertised tile address names, without
-- walking back through other layers' changes.
CREATE INDEX IF NOT EXISTS idx_feature_changes_layer_trunk_generation
    ON honua.feature_changes (layer_id, generation)
    WHERE version_id IS NULL;
