-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Migration: 265_FixBulkUpsertImportFeaturesOrderingAndDatumSrid.sql
-- Fixes three correctness defects in honua.bulk_upsert_import_features:
-- 1. Uses WITH ORDINALITY + ORDER BY ..., ord DESC on keyed rows so duplicate keys
--    within a batch resolve deterministically (last-write-wins) instead of arbitrary order.
-- 2. Preserves rows where any upsert key column is NULL instead of collapsing them via
--    SELECT DISTINCT ON into a single row.
-- 3. Guards datum_source_srid IS NULL when datum_transformation_pipeline is non-empty so
--    format() never emits invalid SQL ("WHEN srid =  THEN").

CREATE OR REPLACE FUNCTION honua.bulk_upsert_import_features(
    schema_name text,
    table_name text,
    wkb_array bytea[],
    source_srid_array integer[],
    target_srid integer,
    properties_array jsonb[],
    key_columns text[],
    datum_source_srid integer DEFAULT NULL,
    datum_transformation_pipeline text DEFAULT NULL)
RETURNS TABLE(processed_count integer, failed_count integer)
LANGUAGE plpgsql
AS $$
DECLARE
    max_i integer;
    processed integer := 0;
    conflict_expression text;
    distinct_expression text;
    non_null_key_predicate text;
    any_null_key_predicate text;
    geometry_expression text;
    key text;
    pipeline text := btrim(datum_transformation_pipeline);
BEGIN
    max_i := array_length(wkb_array, 1);

    IF max_i IS NULL THEN
        RETURN QUERY SELECT 0, 0;
        RETURN;
    END IF;

    IF array_length(source_srid_array, 1) != max_i OR
       array_length(properties_array, 1) != max_i THEN
        RAISE EXCEPTION 'Input arrays must have the same length';
    END IF;

    IF key_columns IS NULL OR array_length(key_columns, 1) IS NULL THEN
        RAISE EXCEPTION 'Upsert load mode requires at least one key column';
    END IF;

    conflict_expression := '';
    distinct_expression := '';
    non_null_key_predicate := '';
    any_null_key_predicate := '';
    FOREACH key IN ARRAY key_columns
    LOOP
        IF key IS NULL OR length(trim(key)) = 0 THEN
            RAISE EXCEPTION 'Upsert key column cannot be null or empty';
        END IF;

        IF length(conflict_expression) > 0 THEN
            conflict_expression := conflict_expression || ', ';
            distinct_expression := distinct_expression || ', ';
            non_null_key_predicate := non_null_key_predicate || ' AND ';
            any_null_key_predicate := any_null_key_predicate || ' OR ';
        END IF;

        conflict_expression := conflict_expression || format('(properties->>%L)', key);
        distinct_expression := distinct_expression || format('(props->>%L)', key);
        non_null_key_predicate := non_null_key_predicate || format('(props->>%L) IS NOT NULL', key);
        any_null_key_predicate := any_null_key_predicate || format('(props->>%L) IS NULL', key);
    END LOOP;

    IF pipeline IS NULL OR length(pipeline) = 0 THEN
        geometry_expression :=
            format('CASE WHEN wkb IS NOT NULL AND srid > 0 THEN ST_Transform(ST_GeomFromWKB(wkb, srid), %s) ELSE NULL END', target_srid);
    ELSIF pipeline = '+proj=noop' THEN
        IF datum_source_srid IS NULL THEN
            geometry_expression := format(
                'CASE WHEN wkb IS NULL OR srid <= 0 THEN NULL ' ||
                'ELSE ST_SetSRID(ST_GeomFromWKB(wkb, srid), %s) END',
                target_srid);
        ELSE
            geometry_expression := format(
                'CASE WHEN wkb IS NULL OR srid <= 0 THEN NULL ' ||
                'WHEN srid = %s THEN ST_SetSRID(ST_GeomFromWKB(wkb, srid), %s) ' ||
                'ELSE ST_Transform(ST_GeomFromWKB(wkb, srid), %s) END',
                datum_source_srid, target_srid, target_srid);
        END IF;
    ELSE
        IF datum_source_srid IS NULL THEN
            geometry_expression := format(
                'CASE WHEN wkb IS NULL OR srid <= 0 THEN NULL ' ||
                'ELSE ST_TransformPipeline(ST_GeomFromWKB(wkb, srid), %L, %s) END',
                pipeline, target_srid);
        ELSE
            geometry_expression := format(
                'CASE WHEN wkb IS NULL OR srid <= 0 THEN NULL ' ||
                'WHEN srid = %s THEN ST_TransformPipeline(ST_GeomFromWKB(wkb, srid), %L, %s) ' ||
                'ELSE ST_Transform(ST_GeomFromWKB(wkb, srid), %s) END',
                datum_source_srid, pipeline, target_srid, target_srid);
        END IF;
    END IF;

    EXECUTE format(
        'WITH input_rows AS (' ||
        '  SELECT wkb, srid, props, ord ' ||
        '  FROM unnest($1, $2, $3) WITH ORDINALITY AS t(wkb, srid, props, ord)' ||
        '), ' ||
        'deduped_keyed AS (' ||
        '  SELECT DISTINCT ON (%s) wkb, srid, props, ord ' ||
        '  FROM input_rows ' ||
        '  WHERE %s ' ||
        '  ORDER BY %s, ord DESC' ||
        '), ' ||
        'null_keyed AS (' ||
        '  SELECT wkb, srid, props, ord ' ||
        '  FROM input_rows ' ||
        '  WHERE %s' ||
        '), ' ||
        'combined AS (' ||
        '  SELECT wkb, srid, props, ord FROM deduped_keyed ' ||
        '  UNION ALL ' ||
        '  SELECT wkb, srid, props, ord FROM null_keyed' ||
        ') ' ||
        'INSERT INTO %I.%I (geometry, properties) ' ||
        'SELECT %s, props ' ||
        'FROM combined ' ||
        'ORDER BY ord ' ||
        'ON CONFLICT (%s) DO UPDATE SET ' ||
        '       geometry = EXCLUDED.geometry, properties = EXCLUDED.properties',
        distinct_expression,
        non_null_key_predicate,
        distinct_expression,
        any_null_key_predicate,
        schema_name, table_name,
        geometry_expression,
        conflict_expression)
    USING wkb_array, source_srid_array, properties_array;

    GET DIAGNOSTICS processed = ROW_COUNT;

    RETURN QUERY SELECT processed, 0;
END;
$$;
