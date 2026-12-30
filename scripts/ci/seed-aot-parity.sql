-- Parity-only seed overlay applied by scripts/ci/verify-aot-runtime-parity.py
-- on top of docker/cng/seed.sql and scripts/ci/seed-serving-formats.sql.
-- Provisions a local geocoding reference row, a second CNG feature layer for
-- spatialJoin, and enables VectorTileServer on the seeded OGC service.

BEGIN;

CREATE TABLE IF NOT EXISTS public.honua_geocode_reference (
    id             bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    display_name   text NOT NULL,
    search_text    text NOT NULL,
    address_number text,
    street_name    text,
    city           text,
    region         text,
    postal_code    text,
    country        text,
    neighborhood   text,
    address_type   text,
    geom           geometry(Point, 4326) NOT NULL
);

INSERT INTO public.honua_geocode_reference (
    display_name, search_text, address_number, street_name,
    city, region, postal_code, country, address_type, geom
)
SELECT
    '100 Harbor Way, Harbor City, CA 94105',
    '100 harbor way harbor city ca 94105',
    '100', 'Harbor Way', 'Harbor City', 'CA', '94105', 'USA', 'PointAddress',
    ST_SetSRID(ST_MakePoint(-122.4194, 37.7749), 4326)
WHERE NOT EXISTS (SELECT 1 FROM public.honua_geocode_reference);

INSERT INTO honua.layers (
    layer_id, layer_name, description, table_schema, table_name,
    primary_key_column, geometry_column, geometry_type, srid, extent,
    default_visibility, enabled, metadata
)
SELECT
    1001, 'CNG Join Features', 'Second point layer for spatial join parity probe',
    table_schema, table_name, primary_key_column, geometry_column, geometry_type,
    srid, extent, default_visibility, enabled, metadata
FROM honua.layers
WHERE layer_id = 1000
ON CONFLICT (layer_id) DO NOTHING;

INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
VALUES ('cng', 1001, 1)
ON CONFLICT (service_name, layer_id) DO NOTHING;

INSERT INTO honua.features (layer_id, geometry, attributes)
SELECT 1001, geometry, attributes
FROM honua.features
WHERE layer_id = 1000
  AND NOT EXISTS (SELECT 1 FROM honua.features WHERE layer_id = 1001);

DO $parity_meta$
DECLARE
    active_snapshot record;
    doc jsonb;
    res1000 jsonb;
    sb1000 jsonb;
    pub1000 jsonb;
    new_rev bigint;
    new_etag text;
BEGIN
    FOR active_snapshot IN
        SELECT s.*
          FROM honua.metadata_v2_snapshots s
          JOIN honua.metadata_v2_current c
            ON c.environment = s.environment
           AND c.revision = s.revision
         WHERE s.environment IN ('default', 'Test')
    LOOP
        doc := active_snapshot.document;
        new_rev := active_snapshot.revision + 1;
        res1000 := jsonb_path_query_first(doc, '$.resources[*] ? (@.metadata.id == "res-cng-1000")');
        sb1000 := jsonb_path_query_first(doc, '$.storageBindings[*] ? (@.metadata.id == "storage-cng-1000")');
        pub1000 := jsonb_path_query_first(doc, '$.publications[*] ? (@.metadata.id == "pub-cng-feature-1000")');

        doc := jsonb_set(doc, '{resources}', doc->'resources' || jsonb_build_array(
            res1000 || jsonb_build_object(
                'metadata', jsonb_build_object('id', 'res-cng-1001', 'name', 'cng-join-features', 'title', 'CNG Join Features'),
                'storageBindingIds', jsonb_build_array('storage-cng-1001'),
                'primaryStorageBindingId', 'storage-cng-1001')));
        doc := jsonb_set(doc, '{storageBindings}', doc->'storageBindings' || jsonb_build_array(
            sb1000 || jsonb_build_object(
                'metadata', jsonb_build_object('id', 'storage-cng-1001', 'name', 'storage-cng-1001'),
                'resourceId', 'res-cng-1001',
                'storageLayerId', 1001)));
        doc := jsonb_set(doc, '{publications}', doc->'publications' || jsonb_build_array(
            pub1000 || jsonb_build_object(
                'metadata', jsonb_build_object('id', 'pub-cng-feature-1001', 'name', '1001', 'title', 'CNG Join Features'),
                'resourceId', 'res-cng-1001',
                'storageBindingId', 'storage-cng-1001',
                'path', '1001',
                'layerIndex', 1001,
                'serviceLocalId', '1001')));
        doc := jsonb_set(doc, '{services}', (
            SELECT jsonb_agg(
                CASE
                    WHEN svc->'metadata'->>'id' = 'svc-cng-feature' THEN
                        jsonb_set(svc, '{publicationIds}', (svc->'publicationIds') || jsonb_build_array('pub-cng-feature-1001'))
                    WHEN svc->'metadata'->>'id' = 'svc-cng-ogc' THEN
                        svc || jsonb_build_object(
                            'protocols', (svc->'protocols') || jsonb_build_array('VectorTileServer'),
                            'enabledProtocols', (svc->'enabledProtocols') || jsonb_build_array('VectorTileServer'))
                    ELSE svc
                END
            ) FROM jsonb_array_elements(doc->'services') svc
        ));
        doc := doc || jsonb_build_object('revision', new_rev, 'generatedAt', NOW());
        new_etag := '"' || md5(doc::text) || '"';
        INSERT INTO honua.metadata_v2_snapshots (
            environment, revision, schema_version, api_version, document, etag, generated_at)
        VALUES (
            active_snapshot.environment, new_rev, active_snapshot.schema_version,
            active_snapshot.api_version, doc, new_etag, NOW());
        UPDATE honua.metadata_v2_current
           SET revision = new_rev, etag = new_etag, activated_at = NOW()
         WHERE environment = active_snapshot.environment;
    END LOOP;
END
$parity_meta$;

COMMIT;
