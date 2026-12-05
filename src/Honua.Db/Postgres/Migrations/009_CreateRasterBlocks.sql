-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Fixed-size raster blocks with a nearest-neighbour overview pyramid (north-up rasters only). One raster_data row keeps the
-- registration and header; readers assemble only the blocks that meet their window, at the coarsest
-- overview level that still resolves the requested cell size.

CREATE TABLE IF NOT EXISTS $HonuaSchema$.raster_blocks (
    id BIGSERIAL PRIMARY KEY,
    raster_data_id BIGINT NOT NULL,
    -- 1 is the native resolution; each further level halves both dimensions.
    overview_factor INTEGER NOT NULL,
    rast raster NOT NULL,
    -- Block envelope in the raster's own CRS, stored without an SRID so one index can hold
    -- blocks of rasters in different CRSs.
    extent geometry NOT NULL,
    -- Per-band NoData of the source raster. ST_Union assigns NoData to bands that had none.
    band_nodata DOUBLE PRECISION[] NOT NULL,

    CONSTRAINT raster_blocks_raster_data_id_fk
        FOREIGN KEY (raster_data_id) REFERENCES $HonuaSchema$.raster_data(id) ON DELETE CASCADE,
    CONSTRAINT raster_blocks_factor_positive CHECK (overview_factor >= 1)
);

CREATE INDEX IF NOT EXISTS idx_raster_blocks_level
    ON $HonuaSchema$.raster_blocks (raster_data_id, overview_factor);

CREATE INDEX IF NOT EXISTS idx_raster_blocks_extent
    ON $HonuaSchema$.raster_blocks USING GIST (extent);

CREATE OR REPLACE FUNCTION $HonuaSchema$.write_raster_blocks(p_raster_data_id bigint, p_raster raster)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, public
AS $$
DECLARE
    block_size CONSTANT integer := 256;
    factor integer := 1;
    level raster := p_raster;
    nodata double precision[];
BEGIN
    DELETE FROM $HonuaSchema$.raster_blocks WHERE raster_data_id = p_raster_data_id;
    IF p_raster IS NULL OR ST_NumBands(p_raster) = 0 THEN
        RETURN;
    END IF;

    nodata := ARRAY(
        SELECT ST_BandNoDataValue(p_raster, band)
        FROM generate_series(1, ST_NumBands(p_raster)) AS band
        ORDER BY band);

    LOOP
        INSERT INTO $HonuaSchema$.raster_blocks (raster_data_id, overview_factor, rast, extent, band_nodata)
        SELECT p_raster_data_id, factor, block, ST_SetSRID(ST_Envelope(block), 0), nodata
        FROM ST_Tile(level, block_size, block_size) AS block;

        -- ST_Resize keeps an axis-aligned grid, which would invent cells outside a skewed footprint.
        EXIT WHEN GREATEST(ST_Width(level), ST_Height(level)) <= block_size
            OR ST_SkewX(p_raster) <> 0 OR ST_SkewY(p_raster) <> 0;

        factor := factor * 2;
        level := ST_Resize(
            level,
            GREATEST(1, ceil(ST_Width(p_raster)::numeric / factor))::integer,
            GREATEST(1, ceil(ST_Height(p_raster)::numeric / factor))::integer,
            'NearestNeighbour');
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION $HonuaSchema$.raster_data_write_blocks()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog, public
AS $$
BEGIN
    PERFORM $HonuaSchema$.write_raster_blocks(NEW.id, NEW.raster);
    RETURN NULL;
END;
$$;

CREATE OR REPLACE TRIGGER trg_raster_data_blocks
    AFTER INSERT OR UPDATE OF raster ON $HonuaSchema$.raster_data
    FOR EACH ROW
    EXECUTE FUNCTION $HonuaSchema$.raster_data_write_blocks();

-- Restores the source NoData on an ST_Union of blocks (NULL removes it from a band).
CREATE OR REPLACE FUNCTION $HonuaSchema$.restore_block_nodata(p_raster raster, p_band_nodata double precision[])
RETURNS raster
LANGUAGE plpgsql
IMMUTABLE
SET search_path = pg_catalog, public
AS $$
DECLARE
    restored raster := p_raster;
    band integer;
BEGIN
    IF p_raster IS NULL THEN
        RETURN NULL;
    END IF;

    FOR band IN 1..ST_NumBands(p_raster) LOOP
        restored := ST_SetBandNoDataValue(restored, band, p_band_nodata[band]);
    END LOOP;

    RETURN restored;
END;
$$;

SELECT $HonuaSchema$.write_raster_blocks(rd.id, rd.raster)
FROM $HonuaSchema$.raster_data rd
WHERE NOT EXISTS (
    SELECT 1 FROM $HonuaSchema$.raster_blocks b WHERE b.raster_data_id = rd.id);
