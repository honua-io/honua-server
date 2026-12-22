-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Refresh Honua-managed geometry-family views created before null-geometry rows were retained,
-- keeping the exact marker comment and view column list.
DO $$
DECLARE
    entry record;
    geometry_column text;
    type_list text;
    source_count integer;
    source_oid oid;
    source_schema text;
    source_table text;
    definition text;
BEGIN
    FOR entry IN
        SELECT n.nspname AS view_schema,
               c.relname AS view_name,
               c.oid AS view_oid,
               obj_description(c.oid, 'pg_class') AS comment_text
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind = 'v'
          AND starts_with(obj_description(c.oid, 'pg_class'), 'honua-geometry-family:')
    LOOP
        geometry_column := substring(entry.comment_text FROM length('honua-geometry-family:') + 1);
        IF geometry_column IS NULL OR geometry_column = '' THEN
            CONTINUE;
        END IF;

        definition := pg_get_viewdef(entry.view_oid, true);
        IF position('IS NULL' IN upper(definition)) > 0 THEN
            CONTINUE;
        END IF;

        type_list := CASE
            WHEN entry.view_name LIKE '%\_\_honua\_pt' ESCAPE '\'
                THEN '''POINT'',''POINTZ'',''POINTM'',''POINTZM'',''MULTIPOINT'',''MULTIPOINTZ'',''MULTIPOINTM'',''MULTIPOINTZM'''
            WHEN entry.view_name LIKE '%\_\_honua\_ln' ESCAPE '\'
                THEN '''LINESTRING'',''LINESTRINGZ'',''LINESTRINGM'',''LINESTRINGZM'',''MULTILINESTRING'',''MULTILINESTRINGZ'',''MULTILINESTRINGM'',''MULTILINESTRINGZM'''
            WHEN entry.view_name LIKE '%\_\_honua\_pg' ESCAPE '\'
                THEN '''POLYGON'',''POLYGONZ'',''POLYGONM'',''POLYGONZM'',''MULTIPOLYGON'',''MULTIPOLYGONZ'',''MULTIPOLYGONM'',''MULTIPOLYGONZM'''
            ELSE NULL
        END;
        IF type_list IS NULL THEN
            CONTINUE;
        END IF;

        SELECT count(DISTINCT d.refobjid), min(d.refobjid)
        INTO source_count, source_oid
        FROM pg_rewrite r
        JOIN pg_depend d ON d.classid = 'pg_rewrite'::regclass AND d.objid = r.oid
        JOIN pg_class tc ON tc.oid = d.refobjid AND tc.relkind IN ('r', 'p')
        WHERE r.ev_class = entry.view_oid
          AND d.refobjid <> entry.view_oid;

        IF source_count <> 1 OR source_oid IS NULL THEN
            CONTINUE;
        END IF;

        IF NOT EXISTS (
            SELECT 1
            FROM pg_attribute a
            WHERE a.attrelid = source_oid
              AND a.attname = geometry_column
              AND a.attnum > 0
              AND NOT a.attisdropped
        ) THEN
            CONTINUE;
        END IF;

        SELECT tn.nspname, tc.relname
        INTO source_schema, source_table
        FROM pg_class tc
        JOIN pg_namespace tn ON tn.oid = tc.relnamespace
        WHERE tc.oid = source_oid;

        EXECUTE format(
            'CREATE OR REPLACE VIEW %I.%I AS SELECT * FROM %I.%I WHERE %I IS NULL OR GeometryType(%I) IN (%s) WITH LOCAL CHECK OPTION',
            entry.view_schema,
            entry.view_name,
            source_schema,
            source_table,
            geometry_column,
            geometry_column,
            type_list
        );
        EXECUTE format(
            'COMMENT ON VIEW %I.%I IS %L',
            entry.view_schema,
            entry.view_name,
            entry.comment_text
        );
    END LOOP;
END $$;
