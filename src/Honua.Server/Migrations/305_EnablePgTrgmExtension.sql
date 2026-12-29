-- Enable pg_trgm when available on the server so local geocoder reference tables
-- can use trigram GIN indexes for infix/approximate address search.
-- Guarded against pg_available_extensions so plain Postgres images without contrib
-- still complete migrations cleanly.
DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM pg_available_extensions WHERE name = 'pg_trgm'
    ) THEN
        EXECUTE 'CREATE EXTENSION IF NOT EXISTS pg_trgm';
    END IF;
END $$;
