-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Persisted RGB-plus-alpha fact. PostGIS drops band color interpretation, so a picture must not
-- infer alpha from the band count: a fourth band is as often near infrared.
ALTER TABLE IF EXISTS $HonuaSchema$.raster_data
    ADD COLUMN IF NOT EXISTS fourth_band_is_alpha boolean NOT NULL DEFAULT FALSE;

COMMENT ON COLUMN $HonuaSchema$.raster_data.fourth_band_is_alpha IS
    'True when import metadata recorded band four as alpha. False draws bands one to three opaque.';
