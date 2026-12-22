-- Additive expand-only migration: add expression GiST indexes on the_geom::geography
-- for public.ways and public.ways_vertices_pgr so nearest-vertex snapping and point
-- barrier lookups can use GiST KNN index scans.

DO $$
BEGIN
    IF to_regclass('public.ways') IS NOT NULL THEN
        CREATE INDEX IF NOT EXISTS idx_ways_the_geom_geography_gist
            ON public.ways USING GIST ((the_geom::geography));
    END IF;

    IF to_regclass('public.ways_vertices_pgr') IS NOT NULL THEN
        CREATE INDEX IF NOT EXISTS idx_ways_vertices_pgr_the_geom_geography_gist
            ON public.ways_vertices_pgr USING GIST ((the_geom::geography));
    END IF;
END
$$;
