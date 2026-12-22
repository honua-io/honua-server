-- Additive expand-only migration: add expression GiST indexes on the_geom::geography
-- for public.ways and public.ways_vertices_pgr so nearest-vertex snapping and point
-- barrier lookups can use GiST KNN index scans. A table loaded in a projected
-- coordinate system is skipped: PostGIS cannot cast its geometries to geography.

DO $$
DECLARE
    network_table text;
BEGIN
    FOR network_table IN
        SELECT geometry_column.f_table_name
        FROM geometry_columns geometry_column
        JOIN spatial_ref_sys reference_system ON reference_system.srid = geometry_column.srid
        WHERE geometry_column.f_table_schema = 'public'
          AND geometry_column.f_table_name IN ('ways', 'ways_vertices_pgr')
          AND geometry_column.f_geometry_column = 'the_geom'
          AND reference_system.proj4text LIKE '%+proj=longlat%'
    LOOP
        EXECUTE format(
            'CREATE INDEX IF NOT EXISTS %I ON public.%I USING GIST ((the_geom::geography))',
            'idx_' || network_table || '_the_geom_geography_gist',
            network_table);
    END LOOP;
END
$$;
