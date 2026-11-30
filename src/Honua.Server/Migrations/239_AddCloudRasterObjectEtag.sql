-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Persist the validated cloud object ETag and byte length alongside the IFD block-offset cache
-- so warm restarts serve tiles without rescanning remote TIFF headers. Rows scanned before this
-- migration keep NULLs and transparently populate on the next scan or refresh. Additive only.
ALTER TABLE $HonuaSchema$.cloud_raster_catalog
    ADD COLUMN IF NOT EXISTS object_etag TEXT,
    ADD COLUMN IF NOT EXISTS object_size_bytes BIGINT;
