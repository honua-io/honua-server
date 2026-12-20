-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Durable Zarr v2/v3 registration catalog shared across server replicas.
-- Kept separate from cloud_raster_catalog (COG-only).
CREATE TABLE IF NOT EXISTS $HonuaSchema$.zarr_store_catalog (
    id                  BIGSERIAL PRIMARY KEY,
    layer_id            INTEGER NOT NULL,
    name                VARCHAR(255) NOT NULL,
    description         TEXT,
    provider            VARCHAR(50) NOT NULL,
    bucket              VARCHAR(255) NOT NULL,
    root_path           VARCHAR(1024) NOT NULL,
    root_version        VARCHAR(255),
    metadata            JSONB,
    metadata_scanned_at TIMESTAMPTZ,
    scan_provenance     JSONB,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at          TIMESTAMPTZ,
    CONSTRAINT fk_zarr_store_layer FOREIGN KEY (layer_id)
        REFERENCES $HonuaSchema$.layers(layer_id) ON DELETE CASCADE,
    CONSTRAINT uq_zarr_store_object UNIQUE (layer_id, provider, bucket, root_path)
);

CREATE INDEX IF NOT EXISTS idx_zarr_store_layer
    ON $HonuaSchema$.zarr_store_catalog (layer_id);

CREATE OR REPLACE FUNCTION $HonuaSchema$.update_zarr_store_catalog_updated_at()
RETURNS TRIGGER AS $$
BEGIN
    NEW.updated_at = NOW();
    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_trigger
        WHERE tgname = 'trg_zarr_store_catalog_updated_at'
          AND tgrelid = '$HonuaSchema$.zarr_store_catalog'::regclass
    ) THEN
        CREATE TRIGGER trg_zarr_store_catalog_updated_at
            BEFORE UPDATE ON $HonuaSchema$.zarr_store_catalog
            FOR EACH ROW
            EXECUTE FUNCTION $HonuaSchema$.update_zarr_store_catalog_updated_at();
    END IF;
END;
$$;
