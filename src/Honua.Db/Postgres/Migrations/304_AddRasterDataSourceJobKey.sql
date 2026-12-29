-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Durable job idempotency identity for staged raster imports so retries and
-- read-path replays converge on the winning raster_data row without duplicates.
ALTER TABLE IF EXISTS $HonuaSchema$.raster_data
    ADD COLUMN IF NOT EXISTS source_job_key TEXT;

CREATE UNIQUE INDEX IF NOT EXISTS uq_raster_data_layer_source_job_key
    ON $HonuaSchema$.raster_data (layer_id, source_job_key)
    WHERE source_job_key IS NOT NULL;
