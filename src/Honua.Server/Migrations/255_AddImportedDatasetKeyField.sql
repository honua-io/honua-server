-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- A Dataset's key field names the attribute that identifies a feature across replace, upsert and
-- append imports. Its type is fixed when it is set. Existing Datasets start without one.
ALTER TABLE $HonuaSchema$.imported_dataset_spatial_metadata
    ADD COLUMN IF NOT EXISTS key_field text CHECK (key_field IS NULL OR char_length(key_field) BETWEEN 1 AND 63),
    ADD COLUMN IF NOT EXISTS key_type text CHECK (key_type IS NULL OR key_type IN ('integer', 'text'));

ALTER TABLE $HonuaSchema$.import_reports
    ADD COLUMN IF NOT EXISTS key_field text;
