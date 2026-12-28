-- Allow network topology generation promotion to update honua.network_datasets
-- via a transaction-local session GUC instead of ALTER TABLE DISABLE/ENABLE TRIGGER
-- (which acquires an ACCESS EXCLUSIVE lock and requires table-owner DDL privileges).
CREATE OR REPLACE FUNCTION honua.track_legacy_network_topology_mapping_update()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
    next_generation BIGINT;
    next_source_revision BIGINT;
    retired_count INTEGER;
BEGIN
    IF current_setting('honua.skip_legacy_topology_trigger', true) = 'on' THEN
        RETURN NEW;
    END IF;

    IF OLD.edge_table IS NOT DISTINCT FROM NEW.edge_table
       AND OLD.vertex_table IS NOT DISTINCT FROM NEW.vertex_table
       AND OLD.srid IS NOT DISTINCT FROM NEW.srid THEN
        RETURN NEW;
    END IF;

    UPDATE honua.network_topology_generations
    SET state = 'retired',
        row_version = row_version + 1,
        updated_at = NEW.updated_at
    WHERE dataset_id = NEW.id
      AND state = 'active'
    RETURNING source_revision + 1 INTO next_source_revision;
    GET DIAGNOSTICS retired_count = ROW_COUNT;

    IF retired_count <> 1 THEN
        RAISE EXCEPTION USING
            ERRCODE = '23514',
            MESSAGE = 'network topology active generation invariant violated';
    END IF;

    SELECT GREATEST(
        NEW.topology_version::bigint,
        COALESCE(MAX(existing.generation) + 1, 1))
    INTO next_generation
    FROM honua.network_topology_generations AS existing
    WHERE existing.dataset_id = NEW.id;

    INSERT INTO honua.network_topology_generations (
        dataset_id,
        generation,
        source_revision,
        state,
        row_version,
        edge_table,
        vertex_table,
        srid,
        created_at,
        updated_at,
        activated_at)
    VALUES (
        NEW.id,
        next_generation,
        next_source_revision,
        'active',
        1,
        NEW.edge_table,
        NEW.vertex_table,
        NEW.srid,
        NEW.updated_at,
        NEW.updated_at,
        now());

    RETURN NEW;
END;
$$;
