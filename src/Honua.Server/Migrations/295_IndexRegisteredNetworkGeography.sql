-- Additive expand-only migration: nearest-vertex snapping and point barriers order by
-- the_geom::geography on whichever tables a network dataset names. The function gives such a
-- table the GiST index that serves them. The server calls it when a dataset is registered or
-- changed; the block below covers datasets that are registered already. Results are the same
-- without the index, so a table that cannot be indexed does not stop the migration. Building
-- it blocks writes and has to finish within a request, so a table over 64 MB is left for an
-- operator to index concurrently.

CREATE OR REPLACE FUNCTION honua.ensure_network_geography_index(network_table text)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    indexed_table regclass := to_regclass(network_table);
BEGIN
    -- PostGIS cannot cast projected geometries to geography, a view cannot be indexed, and a
    -- partitioned parent reports no size to judge the build by.
    IF EXISTS (
        SELECT 1
        FROM pg_class relation
        JOIN pg_namespace namespace ON namespace.oid = relation.relnamespace
        JOIN geometry_columns geometry_column
          ON geometry_column.f_table_schema = namespace.nspname
         AND geometry_column.f_table_name = relation.relname
        JOIN spatial_ref_sys reference_system ON reference_system.srid = geometry_column.srid
        WHERE relation.oid = indexed_table
          AND relation.relkind IN ('r', 'm')
          AND geometry_column.f_geometry_column = 'the_geom'
          AND reference_system.proj4text LIKE '%+proj=longlat%')
       AND NOT EXISTS (
        SELECT 1
        FROM pg_index table_index
        JOIN pg_class index_relation ON index_relation.oid = table_index.indexrelid
        JOIN pg_am access_method ON access_method.oid = index_relation.relam
        WHERE table_index.indrelid = indexed_table
          AND table_index.indisvalid
          AND table_index.indpred IS NULL
          AND access_method.amname = 'gist'
          AND pg_get_indexdef(table_index.indexrelid, 1, true) LIKE '%the_geom::%geography%')
    THEN
        IF pg_relation_size(indexed_table) > 64 * 1024 * 1024 THEN
            RAISE EXCEPTION 'Table % is too large to index here. Run: CREATE INDEX CONCURRENTLY ON % USING GIST ((the_geom::geography))',
                indexed_table, indexed_table;
        END IF;
        EXECUTE format('CREATE INDEX ON %s USING GIST ((the_geom::geography))', indexed_table);
    END IF;
END;
$$;

DO $$
DECLARE
    network_table text;
BEGIN
    FOR network_table IN
        SELECT edge_table FROM honua.network_datasets
        UNION
        SELECT vertex_table FROM honua.network_datasets
    LOOP
        BEGIN
            PERFORM honua.ensure_network_geography_index(network_table);
        EXCEPTION WHEN OTHERS THEN
            RAISE WARNING 'No geography index on routing table %: %', network_table, SQLERRM;
        END;
    END LOOP;
END;
$$;
