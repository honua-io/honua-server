-- Client compatibility certification seed snapshot v1.
-- Canonical source for the generic HTTP client compatibility smoke workflow.
-- This file is intentionally versioned and self-contained so future CI seed
-- changes do not silently alter certification evidence for the same seed name.

CREATE EXTENSION IF NOT EXISTS postgis;
CREATE EXTENSION IF NOT EXISTS postgis_raster;

CREATE SCHEMA IF NOT EXISTS honua;

-- Mirrors src/Honua.Server/Migrations/001_CreateHonuaSchema.sql exactly. On a
-- server-migrated database this CREATE is a no-op and the migrated shape wins; on a
-- fresh database (docker/client-compat) it must produce that same shape, so it must
-- not declare columns the server no longer has. `max_record_count` was such a column:
-- the migrations never create it and nothing in the server reads it (the paging cap
-- comes from Limits:Query configuration and, in Metadata v2, from the service
-- settings slot), so it is not carried here or in the INSERT below.
CREATE TABLE IF NOT EXISTS honua.services (
    service_name VARCHAR(64) PRIMARY KEY,
    description TEXT NOT NULL DEFAULT '',
    srid INT NOT NULL DEFAULT 4326,
    supported_formats TEXT[] NOT NULL DEFAULT '{JSON,GeoJSON}',
    capabilities TEXT[] NOT NULL DEFAULT '{Query,Extract}',
    service_extent GEOMETRY,
    created_at TIMESTAMPTZ DEFAULT NOW(),
    updated_at TIMESTAMPTZ DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS honua.layers (
    layer_id SERIAL PRIMARY KEY,
    layer_name TEXT NOT NULL,
    description TEXT,
    table_name TEXT NOT NULL,
    primary_key_column TEXT NOT NULL DEFAULT 'objectid',
    geometry_column TEXT DEFAULT 'geometry',
    storage_srid INT,
    temporal_column TEXT,
    storage_options JSONB NOT NULL DEFAULT '{}'::jsonb,
    geometry_type TEXT NOT NULL,
    srid INT NOT NULL DEFAULT 4326,
    extent GEOMETRY(POLYGON, 4326),
    min_scale DOUBLE PRECISION,
    max_scale DOUBLE PRECISION,
    default_visibility BOOLEAN NOT NULL DEFAULT TRUE,
    created_at TIMESTAMPTZ DEFAULT NOW()
);

ALTER TABLE IF EXISTS honua.services
    ADD COLUMN IF NOT EXISTS metadata JSONB;

ALTER TABLE IF EXISTS honua.services
    ADD COLUMN IF NOT EXISTS connection_id UUID;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS table_schema TEXT NOT NULL DEFAULT current_schema();

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS primary_key_column TEXT NOT NULL DEFAULT 'objectid';

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS geometry_column TEXT DEFAULT 'geometry';

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS storage_srid INT;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS temporal_column TEXT;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS storage_options JSONB NOT NULL DEFAULT '{}'::jsonb;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS metadata JSONB;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS maplibre_style JSONB;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS geoservices_drawing_info JSONB;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS style_version INT DEFAULT 0;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS style_revised_at TIMESTAMPTZ;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS style_revised_by TEXT;

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS style_change_summary TEXT;

ALTER TABLE IF EXISTS honua.layers
    DROP CONSTRAINT IF EXISTS layers_style_change_summary_length_check;

ALTER TABLE IF EXISTS honua.layers
    ADD CONSTRAINT layers_style_change_summary_length_check
        CHECK (style_change_summary IS NULL OR char_length(style_change_summary) <= 1000);

ALTER TABLE IF EXISTS honua.layers
    ADD COLUMN IF NOT EXISTS enabled BOOLEAN NOT NULL DEFAULT TRUE;

CREATE TABLE IF NOT EXISTS honua.service_layers (
    service_name VARCHAR(64) NOT NULL REFERENCES honua.services(service_name) ON DELETE CASCADE,
    layer_id INT NOT NULL REFERENCES honua.layers(layer_id) ON DELETE CASCADE,
    layer_order INT NOT NULL,
    PRIMARY KEY (service_name, layer_id),
    UNIQUE (service_name, layer_order)
);

CREATE TABLE IF NOT EXISTS honua.layer_fields (
    layer_id INT NOT NULL REFERENCES honua.layers(layer_id) ON DELETE CASCADE,
    field_name VARCHAR(64) NOT NULL,
    field_type VARCHAR(32) NOT NULL,
    field_order INT NOT NULL,
    max_length INT,
    nullable BOOLEAN NOT NULL DEFAULT TRUE,
    default_value TEXT,
    description TEXT,
    domain JSONB,
    hidden BOOLEAN NOT NULL DEFAULT FALSE,
    PRIMARY KEY (layer_id, field_name)
);

CREATE TABLE IF NOT EXISTS honua.raster_data (
    id BIGSERIAL PRIMARY KEY,
    layer_id INTEGER NOT NULL REFERENCES honua.layers(layer_id) ON DELETE CASCADE,
    name VARCHAR(255) NOT NULL,
    description TEXT,
    raster raster NOT NULL,
    acquisition_date TIMESTAMPTZ,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ,
    width INTEGER GENERATED ALWAYS AS (ST_Width(raster)) STORED,
    height INTEGER GENERATED ALWAYS AS (ST_Height(raster)) STORED,
    band_count INTEGER GENERATED ALWAYS AS (ST_NumBands(raster)) STORED,
    pixel_type VARCHAR(10) GENERATED ALWAYS AS (ST_BandPixelType(raster, 1)) STORED,
    srid INTEGER GENERATED ALWAYS AS (ST_SRID(raster)) STORED,
    second_band_is_alpha BOOLEAN NOT NULL DEFAULT FALSE
);
-- Legacy pre-260 storage policy; guarded so re-seeding after migration 260
-- (which drops raster_data.raster) remains idempotent.
DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM pg_catalog.pg_attribute
        WHERE attrelid = 'honua.raster_data'::regclass AND attname = 'raster' AND NOT attisdropped
    ) THEN
        ALTER TABLE honua.raster_data ALTER COLUMN raster SET STORAGE EXTERNAL;
    END IF;
END
$$;

CREATE TABLE IF NOT EXISTS honua.raster_statistics (
    id BIGSERIAL PRIMARY KEY,
    raster_data_id BIGINT NOT NULL REFERENCES honua.raster_data(id) ON DELETE CASCADE,
    band_number INTEGER NOT NULL,
    min_value DOUBLE PRECISION,
    max_value DOUBLE PRECISION,
    mean_value DOUBLE PRECISION,
    std_dev DOUBLE PRECISION,
    valid_pixel_count BIGINT,
    nodata_pixel_count BIGINT,
    computed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT raster_statistics_unique_band UNIQUE (raster_data_id, band_number)
);

CREATE TABLE IF NOT EXISTS honua.raster_tiles (
    id BIGSERIAL PRIMARY KEY,
    raster_data_id BIGINT NOT NULL REFERENCES honua.raster_data(id) ON DELETE CASCADE,
    zoom_level INTEGER NOT NULL,
    tile_x INTEGER NOT NULL,
    tile_y INTEGER NOT NULL,
    tile_data BYTEA NOT NULL,
    content_type VARCHAR(50) NOT NULL DEFAULT 'image/png',
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT raster_tiles_unique_tile UNIQUE (raster_data_id, zoom_level, tile_x, tile_y)
);
ALTER TABLE honua.raster_tiles ALTER COLUMN tile_data SET STORAGE EXTERNAL;

CREATE TABLE IF NOT EXISTS honua.attachments (
    id BIGSERIAL PRIMARY KEY,
    feature_id BIGINT NOT NULL,
    layer_id INT NOT NULL,
    filename TEXT NOT NULL,
    content_type TEXT NOT NULL,
    size BIGINT NOT NULL CHECK (size >= 0),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    storage_path TEXT NOT NULL,
    keywords TEXT
);

CREATE TABLE IF NOT EXISTS honua.relationships (
    id SERIAL PRIMARY KEY,
    layer_id INT NOT NULL REFERENCES honua.layers(layer_id) ON DELETE CASCADE,
    relationship_id INT NOT NULL,
    name TEXT NOT NULL,
    related_layer_id INT NOT NULL REFERENCES honua.layers(layer_id) ON DELETE CASCADE,
    relationship_type TEXT NOT NULL,
    origin_foreign_key TEXT NOT NULL,
    destination_foreign_key TEXT NOT NULL,
    description TEXT,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT relationships_layer_relationship_unique UNIQUE(layer_id, relationship_id),
    CONSTRAINT relationships_valid_ids CHECK(layer_id >= 0 AND related_layer_id >= 0 AND relationship_id > 0),
    CONSTRAINT relationships_valid_fields CHECK(
        LENGTH(name) > 0 AND LENGTH(name) <= 128 AND
        LENGTH(relationship_type) > 0 AND LENGTH(relationship_type) <= 64 AND
        LENGTH(origin_foreign_key) > 0 AND LENGTH(origin_foreign_key) <= 128 AND
        LENGTH(destination_foreign_key) > 0 AND LENGTH(destination_foreign_key) <= 128
    ),
    CONSTRAINT relationships_valid_type CHECK(
        relationship_type IN ('esriRelRoleOrigin', 'esriRelRoleDestination', 'esriRelRoleAny')
    )
);

CREATE TABLE IF NOT EXISTS honua.feature_change_outbox (
    outbox_id        uuid        NOT NULL DEFAULT gen_random_uuid(),
    service_id       text        NOT NULL,
    layer_id         integer     NOT NULL,
    object_id        bigint      NOT NULL,
    operation        text        NOT NULL,
    protocol         text        NOT NULL,
    source_id        text,
    request_id       text        NOT NULL,
    event_id         text        NOT NULL,
    event_payload    jsonb       NOT NULL,
    status           text        NOT NULL DEFAULT 'pending',
    retry_count      integer     NOT NULL DEFAULT 0,
    last_error       text,
    created_at       timestamptz NOT NULL DEFAULT now(),
    claimed_at       timestamptz,
    claim_node_id    text,
    claim_expires_at timestamptz,
    dispatched_at    timestamptz,
    operation_instance_id text,
    correlation_id       text,
    audit_id             text,
    proposal_id          text,
    CONSTRAINT feature_change_outbox_pkey PRIMARY KEY (outbox_id),
    CONSTRAINT feature_change_outbox_status_chk CHECK (
        status IN ('pending', 'claimed', 'dispatched', 'failed', 'dead_lettered')
    )
);

-- Secure connection registry (server migration 006). The Metadata-v2 provider
-- router (FeatureProviderQueryRouter.ResolveBindingAsync) resolves a storage
-- binding's declared connection through PostgresSecureConnectionRegistry, which
-- reads this table. The row set can be empty: GetConnectionAsync returns null on
-- no matching row and the router falls back to the v2 snapshot connection's
-- declared provider ('postgres'). If the table is ABSENT the lookup throws
-- 42P01 "relation honua.data_connections does not exist" and every storage-bound
-- STAC item/search read 500s. STAC item/search began routing through this path
-- in honua-server "fix(stac): enforce bound storage routing" (commit 3d39d1c4),
-- so this self-contained seed must provide the (empty) table the same way the
-- shared PostGIS fixture (tests/python/shared/postgis.py) already does.
CREATE TABLE IF NOT EXISTS honua.data_connections (
    connection_id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    name VARCHAR(64) NOT NULL UNIQUE,
    description TEXT,
    host VARCHAR(255) NOT NULL,
    port INT NOT NULL DEFAULT 5432,
    database_name VARCHAR(64) NOT NULL,
    username VARCHAR(64) NOT NULL,
    provider_name TEXT NOT NULL DEFAULT 'postgis',
    ssl_required BOOLEAN NOT NULL DEFAULT TRUE,
    ssl_mode VARCHAR(16) NOT NULL DEFAULT 'require',
    connection_string_encrypted BYTEA,
    encryption_key_version INT NOT NULL DEFAULT 1,
    secret_ref VARCHAR(255),
    secret_type VARCHAR(32),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    created_by VARCHAR(64) NOT NULL DEFAULT 'system',
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    last_health_check TIMESTAMPTZ,
    health_status VARCHAR(16) DEFAULT 'unknown'
);

CREATE TABLE IF NOT EXISTS honua.metadata_v2_snapshots (
    environment       TEXT          NOT NULL,
    revision          BIGINT        NOT NULL,
    schema_version    TEXT          NOT NULL,
    api_version       TEXT          NOT NULL,
    document          JSONB         NOT NULL,
    etag              TEXT          NOT NULL,
    generated_at      TIMESTAMPTZ   NOT NULL,
    created_at        TIMESTAMPTZ   NOT NULL DEFAULT NOW(),
    PRIMARY KEY (environment, revision)
);

CREATE TABLE IF NOT EXISTS honua.metadata_v2_current (
    environment       TEXT          NOT NULL PRIMARY KEY,
    revision          BIGINT        NOT NULL,
    etag              TEXT          NOT NULL,
    activated_at      TIMESTAMPTZ   NOT NULL DEFAULT NOW(),
    FOREIGN KEY (environment, revision)
        REFERENCES honua.metadata_v2_snapshots(environment, revision)
        ON DELETE RESTRICT
);

CREATE TABLE IF NOT EXISTS honua.features (
    objectid BIGSERIAL PRIMARY KEY,
    layer_id INT NOT NULL,
    geometry GEOMETRY,
    attributes JSONB,
    created_at TIMESTAMPTZ DEFAULT NOW(),
    updated_at TIMESTAMPTZ DEFAULT NOW()
);

-- The canonical migration runner creates the change-tracking function before this CI
-- fixture provisions the runtime table. Reattach the trigger after the table exists so
-- transactional outbox writes can link each mutation to its feature_changes row.
DO $$
BEGIN
    IF to_regclass('honua.features') IS NOT NULL
       AND to_regprocedure('honua.track_feature_changes()') IS NOT NULL THEN
        DROP TRIGGER IF EXISTS trigger_track_feature_changes ON honua.features;
        CREATE TRIGGER trigger_track_feature_changes
            AFTER INSERT OR UPDATE OR DELETE ON honua.features
            FOR EACH ROW
            EXECUTE FUNCTION honua.track_feature_changes();
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS idx_service_layers_service_name ON honua.service_layers(service_name);
CREATE INDEX IF NOT EXISTS idx_service_layers_layer_id ON honua.service_layers(layer_id);
CREATE INDEX IF NOT EXISTS idx_layer_fields_layer_id ON honua.layer_fields(layer_id);
CREATE INDEX IF NOT EXISTS idx_relationships_layer_id ON honua.relationships(layer_id);
CREATE INDEX IF NOT EXISTS idx_relationships_related_layer_id ON honua.relationships(related_layer_id);
CREATE INDEX IF NOT EXISTS idx_features_layer_id ON honua.features(layer_id);
CREATE INDEX IF NOT EXISTS idx_features_geometry ON honua.features USING GIST(geometry);
CREATE INDEX IF NOT EXISTS idx_features_attributes ON honua.features USING GIN(attributes);
CREATE INDEX IF NOT EXISTS idx_raster_data_layer_id ON honua.raster_data(layer_id);
CREATE INDEX IF NOT EXISTS idx_raster_data_layer_id_id ON honua.raster_data(layer_id, id);
CREATE INDEX IF NOT EXISTS idx_raster_data_acquisition_date ON honua.raster_data(acquisition_date);
CREATE INDEX IF NOT EXISTS idx_raster_data_layer_acquisition ON honua.raster_data(layer_id, acquisition_date DESC, created_at DESC, id DESC);
CREATE INDEX IF NOT EXISTS idx_raster_statistics_raster_data_id ON honua.raster_statistics(raster_data_id);
CREATE INDEX IF NOT EXISTS idx_raster_tiles_lookup ON honua.raster_tiles(raster_data_id, zoom_level, tile_x, tile_y);
CREATE INDEX IF NOT EXISTS ix_fco_dispatch ON honua.feature_change_outbox (created_at) WHERE status IN ('pending', 'failed');
CREATE INDEX IF NOT EXISTS ix_fco_claim_recovery ON honua.feature_change_outbox (claim_expires_at) WHERE status = 'claimed';
CREATE INDEX IF NOT EXISTS ix_fco_dead_lettered ON honua.feature_change_outbox (created_at) WHERE status = 'dead_lettered';

ALTER TABLE IF EXISTS honua.feature_change_outbox
    ADD COLUMN IF NOT EXISTS operation_instance_id TEXT,
    ADD COLUMN IF NOT EXISTS correlation_id TEXT,
    ADD COLUMN IF NOT EXISTS audit_id TEXT,
    ADD COLUMN IF NOT EXISTS proposal_id TEXT;
ALTER TABLE IF EXISTS honua.feature_changes
    ADD COLUMN IF NOT EXISTS event_id TEXT,
    ADD COLUMN IF NOT EXISTS operation_instance_id TEXT,
    ADD COLUMN IF NOT EXISTS correlation_id TEXT,
    ADD COLUMN IF NOT EXISTS audit_id TEXT,
    ADD COLUMN IF NOT EXISTS proposal_id TEXT;
ALTER TABLE IF EXISTS honua.alert_events
    ADD COLUMN IF NOT EXISTS source_event_id TEXT,
    ADD COLUMN IF NOT EXISTS job_id TEXT,
    ADD COLUMN IF NOT EXISTS operation_instance_id TEXT,
    ADD COLUMN IF NOT EXISTS correlation_id TEXT,
    ADD COLUMN IF NOT EXISTS audit_id TEXT,
    ADD COLUMN IF NOT EXISTS proposal_id TEXT;
DO $$
BEGIN
    IF to_regclass('honua.feature_changes') IS NOT NULL THEN
        CREATE UNIQUE INDEX IF NOT EXISTS ux_feature_changes_event_id
            ON honua.feature_changes(event_id)
            WHERE event_id IS NOT NULL;
    END IF;
END $$;

CREATE OR REPLACE FUNCTION honua.seed_metadata_v2_compat_snapshot()
RETURNS void
LANGUAGE plpgsql
AS $$
DECLARE
    target_environment text;
    snapshot_document jsonb;
    snapshot_etag text;
BEGIN
    FOREACH target_environment IN ARRAY ARRAY['default', 'Development', 'Test', 'Production']
    LOOP
        WITH
        status_doc AS (
            SELECT jsonb_build_object('lifecycle', 'active', 'state', 'ready') AS value
        ),
        protocols AS (
            SELECT to_jsonb(ARRAY[
                'FeatureServer',
                'MapServer',
                'ImageServer',
                'GPServer',
                'VectorTileServer',
                'OgcFeatures',
                'OGC-API-Maps',
                'OGC-API-Coverages',
                'OGC-API-Tiles',
                'Wfs20',
                'Wms',
                'Wmts',
                'Wcs',
                'OData',
                'Grpc',
                'Stac',
                'Terrain',
                'Elevation'
            ]::text[]) AS value
        ),
        layer_rows AS (
            SELECT
                sl.service_name,
                COALESCE(s.description, '') AS service_description,
                COALESCE(s.capabilities, ARRAY['Query']::text[]) AS service_capabilities,
                l.layer_id,
                l.layer_name,
                COALESCE(l.description, '') AS layer_description,
                COALESCE(NULLIF(l.table_schema, ''), 'public') AS table_schema,
                l.table_name,
                l.geometry_type,
                -- Storage binding options. Layers published onto the shared 'features'
                -- table store attributes in the JSONB 'attributes' column and share the
                -- table across layers via the 'layer_id' discriminator. Mirror the
                -- production BuildPublishedStorageBinding path
                -- (PostgreSqlLayerPublishingService.MetadataV2Graph) so the storage-mapped
                -- reader projects attributes/geometry and constrains reads to this layer's
                -- rows (WHERE layer_id = StorageLayerId). Declare the full physical column
                -- set (schema/table/primaryKey/geometry/attributes/discriminator) so
                -- FeatureStorageMapping.FromMetadata does NOT fall back to the
                -- `geometry.primary` schema field name (`shape`) or bare per-field column
                -- projection — either fallback produces Postgres 42703
                -- "column ... does not exist" at query time. (honua-server#1312, #1356.)
                CASE
                    WHEN l.table_name = 'features' THEN
                        COALESCE(l.storage_options, '{}'::jsonb) || jsonb_build_object(
                            'schemaName', COALESCE(NULLIF(l.table_schema, ''), 'honua'),
                            'tableName', l.table_name,
                            'primaryKeyColumn', COALESCE(NULLIF(l.primary_key_column, ''), 'objectid'),
                            'attributesColumn', 'attributes',
                            'geometryColumn', 'geometry',
                            'layerDiscriminatorColumn', 'layer_id'
                        )
                    ELSE COALESCE(l.storage_options, '{}'::jsonb)
                END AS storage_options,
                -- Access policy carried through from v1 service/layer metadata so a
                -- service declared non-anonymous stays protected after compile. Defaults
                -- to anonymous only when no policy was seeded. (honua-server#1345.)
                COALESCE(s.metadata -> 'accessPolicy', jsonb_build_object('allowAnonymous', true)) AS service_access_policy,
                COALESCE(l.metadata -> 'accessPolicy', jsonb_build_object('allowAnonymous', true)) AS layer_access_policy,
                -- Temporal (time-aware) config carried through from v1 layer metadata so a
                -- layer published with timeInfo compiles into the v2 resource's typed
                -- temporal slot. Only surfaced when a non-empty startTimeField is present.
                -- (honua-server#1910.)
                CASE
                    WHEN NULLIF(l.metadata #>> '{timeInfo,startTimeField}', '') IS NOT NULL THEN
                        jsonb_strip_nulls(jsonb_build_object(
                            'startTimeField', l.metadata #>> '{timeInfo,startTimeField}',
                            'endTimeField', l.metadata #>> '{timeInfo,endTimeField}',
                            'trackIdField', l.metadata #>> '{timeInfo,trackIdField}'
                        ))
                    ELSE NULL
                END AS layer_temporal,
                -- Canonical Metadata v2 resource annotations carried through from v1
                -- layer metadata. The GeoServices FeatureServer reads attachment support
                -- off `resource.metadata.annotations['honua.io/attachments']`
                -- (FeatureServerEndpoints.ResourceSupportsAttachmentsV2), so a layer that
                -- declares it here compiles into a layer that advertises
                -- hasAttachments/supportsQueryAttachments and serves the attachment routes.
                -- Hard-coding '{}' here made every compiled layer attachment-incapable
                -- regardless of what was seeded.
                COALESCE(l.metadata -> 'annotations', '{}'::jsonb) AS layer_annotations,
                l.srid,
                ST_XMin(l.extent)::double precision AS west,
                ST_YMin(l.extent)::double precision AS south,
                ST_XMax(l.extent)::double precision AS east,
                ST_YMax(l.extent)::double precision AS north,
                trim(both '-' from regexp_replace(lower(sl.service_name), '[^a-z0-9]+', '-', 'g')) AS service_part,
                l.layer_id::text AS layer_part
            FROM honua.service_layers sl
            JOIN honua.services s ON s.service_name = sl.service_name
            JOIN honua.layers l ON l.layer_id = sl.layer_id
        ),
        resource_rows AS (
            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object(
                        'id', 'res-layer-' || layer_part,
                        'name', layer_name,
                        'title', layer_name,
                        'description', layer_description,
                        'labels', '{}'::jsonb,
                        'annotations', layer_annotations,
                        'keywords', '[]'::jsonb,
                        'themes', '[]'::jsonb
                    ),
                    'type', 'feature-dataset',
                    'storageBindingIds', jsonb_build_array('storage-layer-' || layer_part),
                    'primaryStorageBindingId', 'storage-layer-' || layer_part,
                    'policyIds', '[]'::jsonb,
                    'schemaFields', COALESCE((
                        SELECT jsonb_agg(
                            jsonb_build_object(
                                'name', lf.field_name,
                                'type', CASE regexp_replace(lower(COALESCE(lf.field_type, '')), '[^a-z0-9]+', '', 'g')
                                    WHEN 'string' THEN 'string'
                                    WHEN 'text' THEN 'string'
                                    WHEN 'integer' THEN 'integer'
                                    WHEN 'int' THEN 'integer'
                                    WHEN 'int32' THEN 'integer'
                                    WHEN 'long' THEN 'biginteger'
                                    WHEN 'bigint' THEN 'biginteger'
                                    WHEN 'int64' THEN 'biginteger'
                                    WHEN 'double' THEN 'double'
                                    WHEN 'float64' THEN 'double'
                                    WHEN 'float' THEN 'float'
                                    WHEN 'single' THEN 'float'
                                    WHEN 'boolean' THEN 'boolean'
                                    WHEN 'bool' THEN 'boolean'
                                    WHEN 'datetime' THEN 'datetime'
                                    WHEN 'timestamp' THEN 'datetime'
                                    WHEN 'date' THEN 'date'
                                    WHEN 'time' THEN 'time'
                                    WHEN 'json' THEN 'json'
                                    WHEN 'jsonb' THEN 'json'
                                    WHEN 'binary' THEN 'binary'
                                    WHEN 'bytes' THEN 'binary'
                                    WHEN 'uuid' THEN 'uuid'
                                    WHEN 'guid' THEN 'uuid'
                                    WHEN 'geometry' THEN 'geometry'
                                    WHEN 'geography' THEN 'geography'
                                    ELSE 'unknown'
                                END,
                                'description', lf.description,
                                'nullable', lf.nullable,
                                'editable', CASE regexp_replace(lower(COALESCE(lf.field_type, '')), '[^a-z0-9]+', '', 'g')
                                    WHEN 'geometry' THEN false
                                    WHEN 'geography' THEN false
                                    ELSE true
                                END,
                                'semanticRoles', to_jsonb(array_remove(ARRAY[
                                    CASE WHEN lf.field_name = 'objectid' THEN 'id.primary' END,
                                    CASE WHEN lf.field_name IN ('shape', 'geometry') THEN 'geometry.primary' END
                                ], NULL))
                            )
                            ORDER BY lf.field_order
                        )
                        FROM honua.layer_fields lf
                        WHERE lf.layer_id = layer_rows.layer_id
                    ), '[]'::jsonb),
                    -- Canonical Metadata v2 relationships compiled from the v1 honua.relationships
                    -- table (migration 003), which is the only place a v1 graph can express a
                    -- layer-to-layer relationship. The GeoServices FeatureServer reads
                    -- `resource.relationships` for BOTH the layer-metadata `relationships[]` array
                    -- and queryRelatedRecords (FeatureServerRelatedRecordsHandler resolves the
                    -- relationship by its Esri id off this list), so hard-coding '[]' here left
                    -- every compiled layer unable to declare or serve related records no matter
                    -- what was seeded into honua.relationships.
                    'relationships', COALESCE((
                        SELECT jsonb_agg(
                            jsonb_strip_nulls(jsonb_build_object(
                                'id', 'rel-' || r.layer_id::text || '-' || r.relationship_id::text,
                                'name', r.name,
                                'description', r.description,
                                'relatedResourceId', 'res-layer-' || r.related_layer_id::text,
                                -- v1 stores the Esri role token; v2 carries the bare role.
                                'role', CASE r.relationship_type
                                    WHEN 'esriRelRoleOrigin' THEN 'origin'
                                    WHEN 'esriRelRoleDestination' THEN 'destination'
                                    ELSE 'any'
                                END,
                                -- v1 has no cardinality column; the Esri default an origin/destination
                                -- foreign-key pair implies is one-to-many.
                                'cardinality', 'one-to-many',
                                'originField', r.origin_foreign_key,
                                'destinationField', r.destination_foreign_key,
                                'esriRelationshipId', r.relationship_id
                            ))
                            ORDER BY r.relationship_id
                        )
                        FROM honua.relationships r
                        WHERE r.layer_id = layer_rows.layer_id
                    ), '[]'::jsonb),
                    'styleResourceIds', '[]'::jsonb,
                    'spatial', jsonb_build_object(
                        'spatialReference', jsonb_build_object(
                            'srid', srid,
                            'crs', 'EPSG:' || srid::text,
                            'isGeographic', srid = 4326
                        ),
                        'geometryType', CASE regexp_replace(lower(COALESCE(geometry_type, '')), '[^a-z0-9]+', '', 'g')
                            WHEN '' THEN 'none'
                            WHEN 'none' THEN 'none'
                            WHEN 'point' THEN 'point'
                            WHEN 'multipoint' THEN 'multipoint'
                            WHEN 'line' THEN 'linestring'
                            WHEN 'linestring' THEN 'linestring'
                            WHEN 'polyline' THEN 'linestring'
                            WHEN 'multiline' THEN 'multilinestring'
                            WHEN 'multilinestring' THEN 'multilinestring'
                            WHEN 'polygon' THEN 'polygon'
                            WHEN 'multipolygon' THEN 'multipolygon'
                            WHEN 'geometrycollection' THEN 'geometrycollection'
                            WHEN 'geometry' THEN 'mixed'
                            WHEN 'mixed' THEN 'mixed'
                            ELSE 'mixed'
                        END,
                        'bbox', jsonb_build_object(
                            'west', west,
                            'south', south,
                            'east', east,
                            'north', north
                        )
                    ),
                    'accessPolicy', layer_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                )
                -- Attach the typed temporal slot only when the v1 layer declared a
                -- start-time field (opt-in time-aware). (honua-server#1910.)
                || CASE WHEN layer_temporal IS NOT NULL
                        THEN jsonb_build_object('temporal', layer_temporal)
                        ELSE '{}'::jsonb END
                AS value,
                ('res-layer-' || layer_part) AS sort_key
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object(
                        'id', 'res-image-layer-' || layer_part,
                        'name', layer_name || ' imagery',
                        'title', layer_name,
                        'description', layer_description,
                        'labels', '{}'::jsonb,
                        'annotations', '{}'::jsonb,
                        'keywords', '[]'::jsonb,
                        'themes', '[]'::jsonb
                    ),
                    'type', 'raster-dataset',
                    'storageBindingIds', jsonb_build_array('storage-image-layer-' || layer_part),
                    'primaryStorageBindingId', 'storage-image-layer-' || layer_part,
                    'policyIds', '[]'::jsonb,
                    'schemaFields', '[]'::jsonb,
                    'relationships', '[]'::jsonb,
                    'styleResourceIds', '[]'::jsonb,
                    'spatial', jsonb_build_object(
                        'spatialReference', jsonb_build_object(
                            'srid', srid,
                            'crs', 'EPSG:' || srid::text,
                            'isGeographic', srid = 4326
                        ),
                        'geometryType', CASE regexp_replace(lower(COALESCE(geometry_type, '')), '[^a-z0-9]+', '', 'g')
                            WHEN '' THEN 'none'
                            WHEN 'none' THEN 'none'
                            WHEN 'point' THEN 'point'
                            WHEN 'multipoint' THEN 'multipoint'
                            WHEN 'line' THEN 'linestring'
                            WHEN 'linestring' THEN 'linestring'
                            WHEN 'polyline' THEN 'linestring'
                            WHEN 'multiline' THEN 'multilinestring'
                            WHEN 'multilinestring' THEN 'multilinestring'
                            WHEN 'polygon' THEN 'polygon'
                            WHEN 'multipolygon' THEN 'multipolygon'
                            WHEN 'geometrycollection' THEN 'geometrycollection'
                            WHEN 'geometry' THEN 'mixed'
                            WHEN 'mixed' THEN 'mixed'
                            ELSE 'mixed'
                        END,
                        'bbox', jsonb_build_object(
                            'west', west,
                            'south', south,
                            'east', east,
                            'north', north
                        )
                    ),
                    'accessPolicy', layer_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('res-image-layer-' || layer_part) AS sort_key
            FROM layer_rows
        ),
        storage_rows AS (
            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'storage-layer-' || layer_part, 'name', 'storage-layer-' || layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'connectionId', NULL,
                    'storageType', 'relational-table',
                    'locator', table_schema || '.' || table_name,
                    'storageLayerId', layer_id,
                    'capabilities', to_jsonb(ARRAY['query', 'filter', 'sort', 'aggregate', 'edit', 'transactions', 'render', 'tile', 'search']::text[]),
                    'options', storage_options,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('storage-layer-' || layer_part) AS sort_key
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'storage-image-layer-' || layer_part, 'name', 'storage-image-layer-' || layer_part),
                    'resourceId', 'res-image-layer-' || layer_part,
                    'connectionId', NULL,
                    'storageType', 'relational-table',
                    'locator', 'honua.raster_data',
                    'storageLayerId', layer_id,
                    'capabilities', to_jsonb(ARRAY['query', 'filter', 'render', 'tile', 'download']::text[]),
                    'options', '{}'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('storage-image-layer-' || layer_part) AS sort_key
            FROM layer_rows
        ),
        service_names AS (
            SELECT DISTINCT service_name, service_part, service_access_policy, service_capabilities
            FROM layer_rows
        ),
        service_rows AS (
            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-feature', 'name', service_name, 'title', service_name),
                    'serviceType', 'esri-feature-service',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['FeatureServer', 'MapServer', 'VectorTileServer', 'OData', 'Grpc', 'OgcFeatures', 'Wfs20', 'Wms', 'Wmts', 'OGC-API-Maps', 'OGC-API-Tiles']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['FeatureServer', 'MapServer', 'VectorTileServer', 'OData', 'Grpc', 'OgcFeatures', 'Wfs20', 'Wms', 'Wmts', 'OGC-API-Maps', 'OGC-API-Tiles']::text[]),
                    'options', jsonb_build_object('capabilities', to_jsonb(service_capabilities)),
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-feature') AS sort_key
            FROM service_names

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-map', 'name', service_name, 'title', service_name),
                    'serviceType', 'esri-map-service',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['MapServer', 'Wms', 'Wmts', 'OGC-API-Maps', 'OGC-API-Tiles']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['MapServer', 'Wms', 'Wmts', 'OGC-API-Maps', 'OGC-API-Tiles']::text[]),
                    'options', '{}'::jsonb,
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-map') AS sort_key
            FROM service_names

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-image', 'name', service_name, 'title', service_name),
                    'serviceType', 'esri-image-service',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['ImageServer', 'Wcs', 'OGC-API-Coverages']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['ImageServer', 'Wcs', 'OGC-API-Coverages']::text[]),
                    'options', '{}'::jsonb,
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-image') AS sort_key
            FROM service_names

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-ogc', 'name', service_name, 'title', service_name),
                    'serviceType', 'ogc-api-features',
                    'route', '/ogc/features',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['OgcFeatures', 'Wfs20']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['OgcFeatures', 'Wfs20']::text[]),
                    'options', '{}'::jsonb,
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-ogc') AS sort_key
            FROM service_names

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'svc-' || service_part || '-stac', 'name', service_name, 'title', service_name),
                    'serviceType', 'stac-api',
                    'route', '/stac',
                    'publicationIds', '[]'::jsonb,
                    'protocols', to_jsonb(ARRAY['Stac']::text[]),
                    'enabledProtocols', to_jsonb(ARRAY['Stac']::text[]),
                    'options', '{}'::jsonb,
                    'accessPolicy', service_access_policy,
                    'status', (SELECT value FROM status_doc),
                    'extensions', '{}'::jsonb
                ) AS value,
                ('svc-' || service_part || '-stac') AS sort_key
            FROM service_names
        ),
        publication_rows AS (
            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object(
                        'id', 'pub-' || service_part || '-image-' || layer_part,
                        'name', layer_part,
                        'title', layer_name,
                        'description', service_description
                    ),
                    'resourceId', 'res-image-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-image',
                    'storageBindingId', 'storage-image-layer-' || layer_part,
                    'publicationType', 'esri-image-layer',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', '[]'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                0 AS sort_order
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'pub-' || service_part || '-ogc-' || layer_part, 'name', layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-ogc',
                    'storageBindingId', 'storage-layer-' || layer_part,
                    'publicationType', 'ogc-collection',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', '[]'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                1 AS sort_order
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'pub-' || service_part || '-feature-' || layer_part, 'name', layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-feature',
                    'storageBindingId', 'storage-layer-' || layer_part,
                    'publicationType', 'esri-feature-layer',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', '[]'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                2 AS sort_order
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'pub-' || service_part || '-map-' || layer_part, 'name', layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-map',
                    'storageBindingId', 'storage-layer-' || layer_part,
                    'publicationType', 'esri-map-layer',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', '[]'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                3 AS sort_order
            FROM layer_rows

            UNION ALL

            SELECT
                jsonb_build_object(
                    'metadata', jsonb_build_object('id', 'pub-' || service_part || '-stac-' || layer_part, 'name', layer_part),
                    'resourceId', 'res-layer-' || layer_part,
                    'serviceId', 'svc-' || service_part || '-stac',
                    'storageBindingId', 'storage-layer-' || layer_part,
                    'publicationType', 'stac-collection',
                    'path', layer_part,
                    'layerIndex', layer_id,
                    'serviceLocalId', layer_part,
                    'supportedFormats', '[]'::jsonb,
                    'capabilities', '[]'::jsonb,
                    'status', (SELECT value FROM status_doc),
                    'options', '{}'::jsonb,
                    'extensions', '{}'::jsonb
                ) AS value,
                service_part,
                layer_id,
                4 AS sort_order
            FROM layer_rows
        )
        SELECT jsonb_build_object(
            'schemaVersion', '2.0.0-alpha.1',
            'apiVersion', 'metadata.honua.io/v2alpha1',
            'revision', 1,
            'environment', target_environment,
            'generatedAt', '2024-01-01T00:00:00Z',
            'namespaces', jsonb_build_array('test'),
            'metadata', jsonb_build_object(
                'id', 'ci-compatibility-seed',
                'name', 'ci-compatibility-seed',
                'title', 'CI compatibility seed',
                'description', 'Authored metadata for the canonical client compatibility fixture.',
                'publisher', 'CI Compatibility Fixture',
                'contactPoint', jsonb_build_object(
                    'name', 'Compatibility Fixture Maintainer',
                    'email', 'fixture-maintainer@example.invalid'
                )
            ),
            'catalogs', '[]'::jsonb,
            'resources', COALESCE((SELECT jsonb_agg(value ORDER BY sort_key) FROM resource_rows), '[]'::jsonb),
            'connections', jsonb_build_array(jsonb_build_object(
                'metadata', jsonb_build_object('id', 'conn-postgres', 'name', 'postgres'),
                'type', 'managed',
                'provider', 'postgres',
                'status', (SELECT value FROM status_doc)
            )),
            'storageBindings', COALESCE((SELECT jsonb_agg(value ORDER BY sort_key) FROM storage_rows), '[]'::jsonb),
            'services', COALESCE((SELECT jsonb_agg(value ORDER BY sort_key) FROM service_rows), '[]'::jsonb),
            'publications', COALESCE((SELECT jsonb_agg(value ORDER BY service_part, layer_id, sort_order) FROM publication_rows), '[]'::jsonb),
            'projectionProfiles', '[]'::jsonb,
            'policies', '[]'::jsonb,
            'roles', '[]'::jsonb,
            'extensionPoints', '[]'::jsonb
        )
        INTO snapshot_document;

        snapshot_etag := '"' || md5(snapshot_document::text) || '"';

        INSERT INTO honua.metadata_v2_snapshots (
            environment,
            revision,
            schema_version,
            api_version,
            document,
            etag,
            generated_at
        )
        VALUES (
            target_environment,
            1,
            '2.0.0-alpha.1',
            'metadata.honua.io/v2alpha1',
            snapshot_document,
            snapshot_etag,
            NOW()
        )
        ON CONFLICT (environment, revision) DO UPDATE SET
            document = EXCLUDED.document,
            etag = EXCLUDED.etag,
            generated_at = EXCLUDED.generated_at;

        INSERT INTO honua.metadata_v2_current (environment, revision, etag)
        VALUES (target_environment, 1, snapshot_etag)
        ON CONFLICT (environment) DO UPDATE SET
            revision = EXCLUDED.revision,
            etag = EXCLUDED.etag,
            activated_at = NOW();
    END LOOP;
END;
$$;

INSERT INTO honua.services (
    service_name, description, srid,
    supported_formats, capabilities, service_extent
)
VALUES (
    'test_service', 'Client compatibility certification service', 4326,
    ARRAY['JSON', 'GeoJSON'],
    ARRAY['Query', 'Extract', 'Create', 'Update', 'Delete', 'Sync'],
    ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326)
)
ON CONFLICT (service_name) DO UPDATE SET
    description = EXCLUDED.description,
    srid = EXCLUDED.srid,
    supported_formats = EXCLUDED.supported_formats,
    capabilities = EXCLUDED.capabilities,
    service_extent = EXCLUDED.service_extent,
    updated_at = NOW();

UPDATE honua.services
SET metadata = jsonb_build_object(
    'accessPolicy', jsonb_build_object('allowAnonymous', true, 'allowAnonymousWrite', true)
)
WHERE service_name = 'test_service';

INSERT INTO honua.layers (
    layer_id, layer_name, description, table_schema, table_name,
    geometry_type, srid, extent, temporal_column, default_visibility
)
VALUES
    (0, 'Test Layer', 'Client compatibility certification layer',
     'honua', 'features', 'Point', 4326,
     ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326), 'created_at', true),
    (10, 'WFS-T Insert Scratch', 'Per-test OWSLib Insert certification layer',
     'honua', 'features', 'Point', 4326,
     ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326), NULL, true),
    (11, 'WFS-T Update Scratch', 'Per-test OWSLib Update certification layer',
     'honua', 'features', 'Point', 4326,
     ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326), NULL, true),
    (12, 'WFS-T Delete Scratch', 'Per-test OWSLib Delete certification layer',
     'honua', 'features', 'Point', 4326,
     ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326), NULL, true)
ON CONFLICT (layer_id) DO UPDATE SET
    layer_name = EXCLUDED.layer_name,
    description = EXCLUDED.description,
    table_schema = EXCLUDED.table_schema,
    table_name = EXCLUDED.table_name,
    geometry_type = EXCLUDED.geometry_type,
    srid = EXCLUDED.srid,
    extent = EXCLUDED.extent,
    temporal_column = EXCLUDED.temporal_column,
    default_visibility = EXCLUDED.default_visibility;

UPDATE honua.layers
SET metadata = jsonb_build_object(
    'accessPolicy', jsonb_build_object('allowAnonymous', true),
    'timeInfo', jsonb_build_object('startTimeField', 'created_at')
)
WHERE layer_id = 0;

UPDATE honua.layers
SET metadata = jsonb_build_object(
    'accessPolicy', jsonb_build_object('allowAnonymous', true, 'allowAnonymousWrite', true)
)
WHERE layer_id IN (10, 11, 12);

INSERT INTO honua.layer_fields (
    layer_id, field_name, field_type, field_order,
    max_length, nullable, default_value, description
)
VALUES
    (0, 'objectid', 'Integer', 0, NULL, false, NULL, 'Object ID'),
    (0, 'name', 'String', 1, 255, true, NULL, 'Name'),
    (0, 'description', 'String', 2, 1024, true, NULL, 'Description'),
    (0, 'shape', 'Geometry', 3, NULL, true, NULL, 'Geometry')
ON CONFLICT (layer_id, field_name) DO NOTHING;

INSERT INTO honua.layer_fields (
    layer_id, field_name, field_type, field_order,
    max_length, nullable, default_value, description
)
SELECT scratch.layer_id, field.field_name, field.field_type, field.field_order,
       field.max_length, field.nullable, NULL, field.description
FROM (VALUES (10), (11), (12)) AS scratch(layer_id)
CROSS JOIN (VALUES
    ('objectid', 'Integer', 0, NULL::integer, false, 'Object ID'),
    ('name', 'String', 1, 255, true, 'Name'),
    ('shape', 'Geometry', 2, NULL::integer, true, 'Geometry')
) AS field(field_name, field_type, field_order, max_length, nullable, description)
ON CONFLICT (layer_id, field_name) DO NOTHING;

INSERT INTO honua.layer_fields (
    layer_id, field_name, field_type, field_order,
    max_length, nullable, default_value, description
)
VALUES
    (0, 'status', 'String', 4, 64, true, NULL, 'Status'),
    (0, 'count', 'Integer', 5, NULL, true, NULL, 'Count'),
    (0, 'ratio', 'Double', 6, NULL, true, NULL, 'Ratio'),
    (0, 'active', 'Boolean', 7, NULL, true, NULL, 'Active flag'),
    (0, 'created_at', 'DateTime', 8, NULL, true, NULL, 'Created timestamp'),
    (0, 'event_date', 'Date', 9, NULL, true, NULL, 'Event date'),
    (0, 'event_time', 'Time', 10, NULL, true, NULL, 'Event time'),
    (0, 'uid', 'Uuid', 11, NULL, true, NULL, 'Unique identifier'),
    (0, 'tags', 'Json', 12, NULL, true, NULL, 'Tag array'),
    (0, 'numbers', 'Json', 13, NULL, true, NULL, 'Number array'),
    -- STAC EO extension cloud-cover queryable. stac-api-validator's Filter Extension
    -- conformance matrix hard-codes `eo:cloud_cover` as the numeric property it filters on,
    -- so the seeded collection must expose it as a real, queryable numeric field for the
    -- Item Search Filter Ext class to pass.
    (0, 'eo:cloud_cover', 'Double', 14, NULL, true, NULL, 'Cloud cover percentage')
ON CONFLICT (layer_id, field_name) DO NOTHING;

INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
VALUES
    ('test_service', 0, 0),
    ('test_service', 10, 10),
    ('test_service', 11, 11),
    ('test_service', 12, 12)
ON CONFLICT (service_name, layer_id) DO NOTHING;

WITH seeded_features AS (
    SELECT *
    FROM (
        VALUES
            ('alpha',   'active',   1,  1.25, true,  '2024-01-01T12:00:00Z', '2024-02-01', '12:34:56', '00000000-0000-0000-0000-000000000001', '["red","blue"]'::jsonb, '[0,1,2]'::jsonb, NULL::text,          'POINT(-122.4900 37.7100)',  5.0::double precision),
            ('beta',    'inactive', 2,  2.50, false, '2024-01-02T12:00:00Z', '2024-02-02', '12:34:56', '00000000-0000-0000-0000-000000000002', '["green"]'::jsonb,      '[1,2,3]'::jsonb, 'description_1',   'POINT(-122.4750 37.7200)',  8.0::double precision),
            ('gamma',   'active',   3,  3.75, true,  '2024-01-03T12:00:00Z', '2024-02-03', '12:34:56', '00000000-0000-0000-0000-000000000003', '["red","blue"]'::jsonb, '[2,3,4]'::jsonb, 'description_2',   'POINT(-122.4600 37.7300)', 25.0::double precision),
            ('delta',   'inactive', 4,  5.00, false, '2024-01-04T12:00:00Z', '2024-02-04', '12:34:56', '00000000-0000-0000-0000-000000000004', '["green"]'::jsonb,      '[3,4,5]'::jsonb, NULL::text,          'POINT(-122.4450 37.7400)', 60.0::double precision),
            ('epsilon', 'active',   5,  6.25, true,  '2024-01-05T12:00:00Z', '2024-02-05', '12:34:56', '00000000-0000-0000-0000-000000000005', '["red","blue"]'::jsonb, '[4,5,6]'::jsonb, 'description_4',   'POINT(-122.4300 37.7500)',  9.0::double precision),
            ('zeta',    'inactive', 6,  7.50, false, '2024-01-06T12:00:00Z', '2024-02-06', '12:34:56', '00000000-0000-0000-0000-000000000006', '["green"]'::jsonb,      '[5,6,7]'::jsonb, 'description_5',   'POINT(-122.4150 37.7600)', 75.0::double precision),
            ('eta',     'active',   7,  8.75, true,  '2024-01-07T12:00:00Z', '2024-02-07', '12:34:56', '00000000-0000-0000-0000-000000000007', '["red","blue"]'::jsonb, '[6,7,8]'::jsonb, NULL::text,          'POINT(-122.4000 37.7700)',  2.0::double precision),
            ('theta',   'inactive', 8, 10.00, false, '2024-01-08T12:00:00Z', '2024-02-08', '12:34:56', '00000000-0000-0000-0000-000000000008', '["green"]'::jsonb,      '[7,8,9]'::jsonb, 'description_7',   'POINT(-122.3850 37.7800)', 95.0::double precision),
            ('iota',    'active',   9, 11.25, true,  '2024-01-09T12:00:00Z', '2024-02-09', '12:34:56', '00000000-0000-0000-0000-000000000009', '["red","blue"]'::jsonb, '[8,9,10]'::jsonb, 'description_8',  'POINT(-122.3700 37.7900)',  7.0::double precision),
            ('lambda',  'inactive',10, 12.50, false, '2024-01-10T12:00:00Z', '2024-02-10', '12:34:56', '00000000-0000-0000-0000-000000000010', '["green"]'::jsonb,      '[9,10,11]'::jsonb, NULL::text,        NULL::text,                 NULL::double precision)
    ) AS seed(
        name,
        status,
        feature_count,
        ratio,
        active_flag,
        created_at,
        event_date,
        event_time,
        uid,
        tags,
        numbers,
        description,
        wkt,
        cloud_cover
    )
)
INSERT INTO honua.features (layer_id, geometry, attributes)
SELECT
    0,
    CASE
        WHEN wkt IS NULL THEN NULL
        ELSE ST_SetSRID(ST_GeomFromText(wkt), 4326)
    END,
    jsonb_build_object(
        'name', name,
        'status', status,
        'count', feature_count,
        'ratio', ratio,
        'active', active_flag,
        'created_at', created_at,
        'event_date', event_date,
        'event_time', event_time,
        'uid', uid,
        'tags', tags,
        'numbers', numbers,
        'description', description,
        'eo:cloud_cover', cloud_cover
    )
FROM seeded_features
WHERE NOT EXISTS (
    SELECT 1
    FROM honua.features
    WHERE layer_id = 0
);

INSERT INTO honua.features (layer_id, geometry, attributes)
SELECT layer_id,
       ST_SetSRID(ST_MakePoint(-122.42, 37.76), 4326),
       jsonb_build_object('name', feature_name)
FROM (VALUES
    (11, 'owslib-update-before'),
    (12, 'owslib-delete-target')
) AS scratch(layer_id, feature_name)
WHERE NOT EXISTS (SELECT 1 FROM honua.features existing WHERE existing.layer_id = scratch.layer_id);

-- Keep layer 0's COG source aligned with the ImageServer/Maps fixture in
-- base-schema.sql. The standalone PyQGIS workflow applies this SQL directly,
-- while the Docker seed publishes cog/0/1.tif before its client cells run.
DO $$
DECLARE
    v_raster_id bigint;
    v_raster raster := ST_AddBand(
        ST_MakeEmptyRaster(64, 64, -122.5, 37.84, 0.00234375, -0.0021875, 0, 0, 4326),
        '8BUI'::text,
        128,
        0);
BEGIN
    SELECT id INTO v_raster_id
    FROM honua.raster_data
    WHERE layer_id = 0 AND name = 'Test Raster'
    LIMIT 1;

    IF v_raster_id IS NULL THEN
        IF to_regprocedure('honua.insert_raster_data(integer,text,raster,text,timestamptz,boolean,timestamptz)') IS NOT NULL THEN
            v_raster_id := honua.insert_raster_data(
                0,
                'Test Raster',
                v_raster,
                'Deterministic raster for client compatibility tests');
        ELSE
            EXECUTE 'INSERT INTO honua.raster_data (layer_id, name, description, raster) VALUES ($1, $2, $3, $4) RETURNING id'
                INTO v_raster_id
                USING 0, 'Test Raster', 'Deterministic raster for client compatibility tests', v_raster;
        END IF;
    END IF;

    INSERT INTO honua.raster_statistics (
        raster_data_id, band_number, min_value, max_value, mean_value,
        std_dev, valid_pixel_count, nodata_pixel_count
    )
    VALUES (v_raster_id, 1, 128, 128, 128, 0, 4096, 0)
    ON CONFLICT (raster_data_id, band_number) DO UPDATE SET
        min_value = EXCLUDED.min_value,
        max_value = EXCLUDED.max_value,
        mean_value = EXCLUDED.mean_value,
        std_dev = EXCLUDED.std_dev,
        valid_pixel_count = EXCLUDED.valid_pixel_count,
        nodata_pixel_count = EXCLUDED.nodata_pixel_count,
        computed_at = NOW();
END
$$;

-- Additive desktop fixtures in a separate service: existing test_service layers
-- and read counts remain unchanged. Both relationship endpoints share a service.
INSERT INTO honua.services (
    service_name, description, srid, supported_formats, capabilities, service_extent, metadata
)
VALUES (
    'cert_relations', 'Desktop attachment and related-record fixtures', 4326,
    ARRAY['JSON', 'GeoJSON'], ARRAY['Query', 'Create', 'Update', 'Delete'],
    ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326),
    jsonb_build_object('accessPolicy', jsonb_build_object('allowAnonymous', true))
)
ON CONFLICT (service_name) DO NOTHING;

INSERT INTO honua.layers (
    layer_id, layer_name, description, table_schema, table_name,
    geometry_type, srid, extent, temporal_column, default_visibility
)
VALUES
    (20, 'Attachment Fixture', 'Attachment-enabled certification layer',
     'honua', 'features', 'Point', 4326,
     ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326), NULL, true),
    (21, 'Related Assets', 'Related-records origin certification layer',
     'honua', 'features', 'Point', 4326,
     ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326), NULL, true),
    (22, 'Related Inspections', 'Related-records destination certification layer',
     'honua', 'features', 'Point', 4326,
     ST_MakeEnvelope(-122.5, 37.7, -122.35, 37.84, 4326), NULL, true)
ON CONFLICT (layer_id) DO UPDATE SET
    layer_name = EXCLUDED.layer_name,
    description = EXCLUDED.description,
    table_schema = EXCLUDED.table_schema,
    table_name = EXCLUDED.table_name,
    geometry_type = EXCLUDED.geometry_type,
    srid = EXCLUDED.srid,
    extent = EXCLUDED.extent,
    temporal_column = EXCLUDED.temporal_column,
    default_visibility = EXCLUDED.default_visibility;

-- Layer 20 opts into attachments through the canonical Metadata v2 resource
-- annotation the FeatureServer reads (ResourceSupportsAttachmentsV2 accepts
-- 'honua.io/attachments' or the legacy 'supportsAttachments' spelling).
-- Anonymous write is granted for the same reason layers 10-12 have it: the
-- attachment mutation routes (addAttachment / updateAttachment /
-- deleteAttachments) are part of what a client lane certifies and the fixture
-- has no credentialed principal.
UPDATE honua.layers
SET metadata = jsonb_build_object(
    'accessPolicy', jsonb_build_object('allowAnonymous', true, 'allowAnonymousWrite', true),
    'annotations', jsonb_build_object('honua.io/attachments', 'true')
)
WHERE layer_id = 20;

UPDATE honua.layers
SET metadata = jsonb_build_object(
    'accessPolicy', jsonb_build_object('allowAnonymous', true)
)
WHERE layer_id IN (21, 22);

INSERT INTO honua.layer_fields (
    layer_id, field_name, field_type, field_order,
    max_length, nullable, default_value, description
)
VALUES
    (20, 'objectid', 'Integer', 0, NULL, false, NULL, 'Object ID'),
    (20, 'name', 'String', 1, 255, true, NULL, 'Name'),
    (20, 'shape', 'Geometry', 2, NULL, true, NULL, 'Geometry'),
    (21, 'objectid', 'Integer', 0, NULL, false, NULL, 'Object ID'),
    (21, 'asset_id', 'String', 1, 64, false, NULL, 'Asset identifier'),
    (21, 'name', 'String', 2, 255, true, NULL, 'Name'),
    (21, 'shape', 'Geometry', 3, NULL, true, NULL, 'Geometry'),
    (22, 'objectid', 'Integer', 0, NULL, false, NULL, 'Object ID'),
    (22, 'asset_id', 'String', 1, 64, false, NULL, 'Asset identifier'),
    (22, 'note', 'String', 2, 255, true, NULL, 'Inspection note'),
    (22, 'shape', 'Geometry', 3, NULL, true, NULL, 'Geometry')
ON CONFLICT (layer_id, field_name) DO NOTHING;

INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
VALUES
    ('cert_relations', 20, 20),
    ('cert_relations', 21, 21),
    ('cert_relations', 22, 22)
ON CONFLICT (service_name, layer_id) DO NOTHING;

-- Attachment parents. The attachment rows themselves are created through the
-- server's own addAttachment route by docker/client-compat/seed/run.sh: an
-- attachment is two halves -- the honua.attachments row AND the bytes in the
-- configured file storage -- and only the server can write the second half, so
-- a SQL-only seed would advertise attachments whose download path 404s.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
VALUES
    (9001, 20, ST_SetSRID(ST_MakePoint(-122.4200, 37.7600), 4326),
     jsonb_build_object('name', 'attachment-parent-a')),
    (9002, 20, ST_SetSRID(ST_MakePoint(-122.4100, 37.7650), 4326),
     jsonb_build_object('name', 'attachment-parent-b'))
ON CONFLICT (objectid) DO NOTHING;

INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
VALUES
    (9101, 21, ST_SetSRID(ST_MakePoint(-122.4300, 37.7700), 4326),
     jsonb_build_object('asset_id', 'A-100', 'name', 'pump-station-a')),
    (9102, 21, ST_SetSRID(ST_MakePoint(-122.4250, 37.7750), 4326),
     jsonb_build_object('asset_id', 'A-200', 'name', 'pump-station-b'))
ON CONFLICT (objectid) DO NOTHING;

-- Two inspections for A-100 and one for A-200, so a relatedRecords response that
-- ignores the foreign key (returning every row, or one row per origin) is
-- distinguishable from a correct one.
INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
VALUES
    (9201, 22, ST_SetSRID(ST_MakePoint(-122.4300, 37.7710), 4326),
     jsonb_build_object('asset_id', 'A-100', 'note', 'annual inspection')),
    (9202, 22, ST_SetSRID(ST_MakePoint(-122.4300, 37.7720), 4326),
     jsonb_build_object('asset_id', 'A-100', 'note', 'follow-up inspection')),
    (9203, 22, ST_SetSRID(ST_MakePoint(-122.4250, 37.7760), 4326),
     jsonb_build_object('asset_id', 'A-200', 'note', 'annual inspection'))
ON CONFLICT (objectid) DO NOTHING;

-- Both sides of the relationship are declared so each layer advertises it and
-- queryRelatedRecords answers from either direction (an Esri client reads the
-- origin's relationships[] to offer "related records", and the destination's to
-- walk back to its parent).
INSERT INTO honua.relationships (
    layer_id, relationship_id, name, related_layer_id,
    relationship_type, origin_foreign_key, destination_foreign_key, description
)
VALUES
    (21, 1, 'InspectionsByAsset', 22,
     'esriRelRoleOrigin', 'asset_id', 'asset_id',
     'Inspections recorded against an asset'),
    (22, 1, 'AssetForInspection', 21,
     'esriRelRoleDestination', 'asset_id', 'asset_id',
     'Asset an inspection was recorded against')
ON CONFLICT (layer_id, relationship_id) DO UPDATE SET
    name = EXCLUDED.name,
    related_layer_id = EXCLUDED.related_layer_id,
    relationship_type = EXCLUDED.relationship_type,
    origin_foreign_key = EXCLUDED.origin_foreign_key,
    destination_foreign_key = EXCLUDED.destination_foreign_key,
    description = EXCLUDED.description;

-- Explicit fixture ids must not collide with later sequence-assigned client edits.
SELECT setval(pg_get_serial_sequence('honua.features', 'objectid'),
              GREATEST((SELECT max(objectid) FROM honua.features),
                       (SELECT last_value FROM honua.features_objectid_seq)));

SELECT honua.seed_metadata_v2_compat_snapshot();
