-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- honua:compatibility-review reason=pre-GA cutover drops the monolithic raster_data.raster payload column after backfilling raster_blocks and explicit header columns
-- honua:reader-incompatible reason=prior readers reference raster_data.raster directly instead of raster_blocks and header columns

-- Moves raster_data header metadata onto stored columns, drops the whole-raster payload column
-- raster_data.raster, and provides insert_raster_data() to atomically store headers and blocks.

CREATE TABLE IF NOT EXISTS $HonuaSchema$.raster_blocks (
    id BIGSERIAL PRIMARY KEY,
    raster_data_id BIGINT NOT NULL,
    overview_factor INTEGER NOT NULL,
    rast raster NOT NULL,
    extent geometry NOT NULL,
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

DO $$
DECLARE
    has_raster_column boolean;
    col_name text;
BEGIN
    IF to_regclass('$HonuaSchema$.raster_data') IS NULL THEN
        RETURN;
    END IF;

    SELECT EXISTS (
        SELECT 1
        FROM pg_catalog.pg_attribute a
        WHERE a.attrelid = to_regclass('$HonuaSchema$.raster_data')
          AND a.attname = 'raster'
          AND NOT a.attisdropped
    ) INTO has_raster_column;

    IF has_raster_column THEN
        PERFORM $HonuaSchema$.write_raster_blocks(rd.id, rd.raster)
        FROM $HonuaSchema$.raster_data rd
        WHERE rd.raster IS NOT NULL
          AND NOT EXISTS (
              SELECT 1 FROM $HonuaSchema$.raster_blocks b WHERE b.raster_data_id = rd.id);

        FOREACH col_name IN ARRAY ARRAY['width', 'height', 'band_count', 'pixel_type', 'srid'] LOOP
            IF EXISTS (
                SELECT 1
                FROM pg_catalog.pg_attribute a
                WHERE a.attrelid = to_regclass('$HonuaSchema$.raster_data')
                  AND a.attname = col_name
                  AND NOT a.attisdropped
                  AND a.attgenerated <> ''
            ) THEN
                EXECUTE format('ALTER TABLE $HonuaSchema$.raster_data ALTER COLUMN %I DROP EXPRESSION', col_name);
            END IF;
        END LOOP;
    END IF;

    ALTER TABLE $HonuaSchema$.raster_data
        ADD COLUMN IF NOT EXISTS width INTEGER,
        ADD COLUMN IF NOT EXISTS height INTEGER,
        ADD COLUMN IF NOT EXISTS band_count INTEGER,
        ADD COLUMN IF NOT EXISTS pixel_type VARCHAR(10),
        ADD COLUMN IF NOT EXISTS srid INTEGER,
        ADD COLUMN IF NOT EXISTS description TEXT,
        ADD COLUMN IF NOT EXISTS second_band_is_alpha BOOLEAN NOT NULL DEFAULT FALSE,
        ADD COLUMN IF NOT EXISTS upper_left_x DOUBLE PRECISION,
        ADD COLUMN IF NOT EXISTS upper_left_y DOUBLE PRECISION,
        ADD COLUMN IF NOT EXISTS scale_x DOUBLE PRECISION,
        ADD COLUMN IF NOT EXISTS scale_y DOUBLE PRECISION,
        ADD COLUMN IF NOT EXISTS skew_x DOUBLE PRECISION NOT NULL DEFAULT 0,
        ADD COLUMN IF NOT EXISTS skew_y DOUBLE PRECISION NOT NULL DEFAULT 0,
        ADD COLUMN IF NOT EXISTS band_nodata DOUBLE PRECISION[] NOT NULL DEFAULT ARRAY[]::double precision[],
        ADD COLUMN IF NOT EXISTS convex_hull geometry,
        ADD COLUMN IF NOT EXISTS envelope geometry;

    IF has_raster_column THEN
        UPDATE $HonuaSchema$.raster_data
        SET width = ST_Width(raster),
            height = ST_Height(raster),
            band_count = ST_NumBands(raster),
            pixel_type = CASE WHEN ST_NumBands(raster) > 0 THEN ST_BandPixelType(raster, 1) ELSE NULL END,
            srid = ST_SRID(raster),
            upper_left_x = ST_UpperLeftX(raster),
            upper_left_y = ST_UpperLeftY(raster),
            scale_x = ST_ScaleX(raster),
            scale_y = ST_ScaleY(raster),
            skew_x = ST_SkewX(raster),
            skew_y = ST_SkewY(raster),
            band_nodata = ARRAY(
                SELECT ST_BandNoDataValue(raster, band)
                FROM generate_series(1, ST_NumBands(raster)) AS band
                ORDER BY band),
            convex_hull = ST_ConvexHull(raster),
            envelope = ST_Envelope(raster)
        WHERE raster IS NOT NULL
          AND upper_left_x IS NULL;

        DROP TRIGGER IF EXISTS trg_raster_data_blocks ON $HonuaSchema$.raster_data;
        DROP FUNCTION IF EXISTS $HonuaSchema$.raster_data_write_blocks();
        DROP INDEX IF EXISTS $HonuaSchema$.idx_raster_data_raster_gist;
        DROP INDEX IF EXISTS $HonuaSchema$.idx_raster_data_envelope;
        ALTER TABLE $HonuaSchema$.raster_data DROP COLUMN raster;
    END IF;
END
$$;

CREATE INDEX IF NOT EXISTS idx_raster_data_convex_hull
    ON $HonuaSchema$.raster_data USING GIST (convex_hull);

CREATE INDEX IF NOT EXISTS idx_raster_data_envelope_geom
    ON $HonuaSchema$.raster_data USING GIST (envelope);

CREATE OR REPLACE FUNCTION $HonuaSchema$.insert_raster_data(
    p_layer_id integer,
    p_name text,
    p_raster raster,
    p_description text DEFAULT NULL,
    p_acquisition_date timestamptz DEFAULT NULL,
    p_second_band_is_alpha boolean DEFAULT FALSE,
    p_created_at timestamptz DEFAULT NULL)
RETURNS bigint
LANGUAGE plpgsql
SET search_path = pg_catalog, public
AS $$
DECLARE
    v_id bigint;
    v_band_count integer;
    v_nodata double precision[];
BEGIN
    IF p_raster IS NULL THEN
        RAISE EXCEPTION 'p_raster must not be null';
    END IF;

    v_band_count := ST_NumBands(p_raster);
    v_nodata := ARRAY(
        SELECT ST_BandNoDataValue(p_raster, band)
        FROM generate_series(1, v_band_count) AS band
        ORDER BY band);

    INSERT INTO $HonuaSchema$.raster_data (
        layer_id, name, description, acquisition_date, created_at, second_band_is_alpha,
        width, height, band_count, pixel_type, srid,
        upper_left_x, upper_left_y, scale_x, scale_y, skew_x, skew_y,
        band_nodata, convex_hull, envelope)
    VALUES (
        p_layer_id,
        p_name,
        p_description,
        p_acquisition_date,
        COALESCE(p_created_at, NOW()),
        COALESCE(p_second_band_is_alpha, FALSE),
        ST_Width(p_raster),
        ST_Height(p_raster),
        v_band_count,
        CASE WHEN v_band_count > 0 THEN ST_BandPixelType(p_raster, 1) ELSE NULL END,
        ST_SRID(p_raster),
        ST_UpperLeftX(p_raster),
        ST_UpperLeftY(p_raster),
        ST_ScaleX(p_raster),
        ST_ScaleY(p_raster),
        ST_SkewX(p_raster),
        ST_SkewY(p_raster),
        v_nodata,
        ST_ConvexHull(p_raster),
        ST_Envelope(p_raster))
    RETURNING id INTO v_id;

    PERFORM $HonuaSchema$.write_raster_blocks(v_id, p_raster);
    RETURN v_id;
END;
$$;
