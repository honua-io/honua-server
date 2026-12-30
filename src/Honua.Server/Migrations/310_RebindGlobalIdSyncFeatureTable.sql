-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Rebind stale honua.features references inside sync_metadata_global_id_indexes() when adopting
-- a non-default Database:Schema, then re-invoke it so unique global-ID indexes exist on the moved table.
DO $$
DECLARE
    target_schema text := (SELECT nspname FROM pg_catalog.pg_namespace
        WHERE oid = to_regnamespace('$HonuaSchema$'));
    fn record;
    fn_def text;
    updated_def text;
BEGIN
    IF target_schema IS NULL OR target_schema = 'honua' THEN
        RETURN;
    END IF;

    FOR fn IN
        SELECT p.oid, n.nspname
        FROM pg_catalog.pg_proc p
        JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
        WHERE n.nspname IN ('honua', target_schema)
          AND p.proname = 'sync_metadata_global_id_indexes'
    LOOP
        fn_def := pg_catalog.pg_get_functiondef(fn.oid);
        updated_def := regexp_replace(
            fn_def,
            '"?honua"?\.features\y',
            format('%I.features', target_schema),
            'gi'
        );
        IF updated_def IS DISTINCT FROM fn_def THEN
            EXECUTE updated_def;
        END IF;

        IF to_regclass(format('%I.%I', target_schema, 'metadata_v2_current')) IS NOT NULL
           AND to_regclass(format('%I.%I', target_schema, 'metadata_v2_snapshots')) IS NOT NULL THEN
            EXECUTE format('SELECT %I.sync_metadata_global_id_indexes()', fn.nspname);
        END IF;
    END LOOP;
END
$$;
