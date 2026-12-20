-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Stores an ordered composite key field list and per-part types alongside the single-column
-- key_field/key_type columns so Datasets keep backward compatibility for single-column keys.
ALTER TABLE $HonuaSchema$.imported_dataset_spatial_metadata
    ADD COLUMN IF NOT EXISTS key_fields text[] CHECK (key_fields IS NULL OR cardinality(key_fields) >= 1),
    ADD COLUMN IF NOT EXISTS key_types text[] CHECK (key_types IS NULL OR (key_fields IS NOT NULL AND cardinality(key_types) = cardinality(key_fields)));
