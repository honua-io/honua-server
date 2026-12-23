-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Ellipsoidal heights in metres. A NULL height is unknown, so readers can tell it from a flat
-- scene at zero.
ALTER TABLE honua.scene_datasets
    ADD COLUMN IF NOT EXISTS extent_zmin DOUBLE PRECISION,
    ADD COLUMN IF NOT EXISTS extent_zmax DOUBLE PRECISION
        CONSTRAINT scene_datasets_vertical_extent CHECK (
            (extent_zmin IS NULL) = (extent_zmax IS NULL)
            AND (extent_zmin IS NULL OR (extent_xmin IS NOT NULL AND extent_zmin <= extent_zmax))
        );
