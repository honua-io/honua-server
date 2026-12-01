-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Migration 231 moves the shared managed features table into a non-default Database:Schema
-- and updates managed layers.table_schema rows, but persisted Metadata v2 snapshots taken
-- before the schema switch can still name public.features (or honua.features) in their
-- storageBindings JSON and metadata_v2_storage_bindings_idx sidecar rows (#9649).
-- Rewrite only managed-store feature bindings (connectionId absent, sourceBacked not true,
-- carrying the shared features discriminator or managedStore marker) to the configured schema.
-- honua:migration-phase contract
-- honua:compatibility-review reason=#9649 nodes on a non-default schema already write $HonuaSchema$.features; old nodes must be drained before persisted snapshots are repointed

DO $$
DECLARE
    target_schema text := (SELECT nspname FROM pg_catalog.pg_namespace
        WHERE oid = to_regnamespace('$HonuaSchema$'));
    target_locator text;
BEGIN
    IF target_schema IS NULL OR target_schema = 'honua' THEN
        RETURN;
    END IF;

    IF to_regclass(format('%I.%I', target_schema, 'metadata_v2_snapshots')) IS NULL THEN
        RETURN;
    END IF;

    target_locator := target_schema || '.features';

    EXECUTE format($sql$
        WITH candidates AS (
            SELECT
                s.environment,
                s.revision,
                (
                    SELECT jsonb_agg(
                        CASE
                            WHEN coalesce(b.elem ->> 'connectionId', '') = ''
                             AND lower(coalesce(b.elem ->> 'storageType', '')) = 'relational-table'
                             AND lower(coalesce(b.elem -> 'options' ->> 'sourceBacked', 'false')) <> 'true'
                             AND (
                                 lower(coalesce(b.elem -> 'options' ->> 'managedStore', 'false')) = 'true'
                                 OR (
                                     lower(coalesce(b.elem -> 'options' ->> 'attributesColumn', '')) = 'attributes'
                                     AND lower(coalesce(b.elem -> 'options' ->> 'layerDiscriminatorColumn', '')) = 'layer_id'
                                 )
                             )
                             AND (
                                 lower(coalesce(b.elem ->> 'locator', '')) IN ('public.features', 'honua.features')
                                 OR (
                                     lower(coalesce(b.elem -> 'options' ->> 'tableName', '')) = 'features'
                                     AND lower(coalesce(b.elem -> 'options' ->> 'schemaName', '')) IN ('public', 'honua')
                                 )
                             )
                            THEN
                                (
                                    CASE
                                        WHEN lower(coalesce(b.elem ->> 'locator', '')) IN ('public.features', 'honua.features')
                                        THEN jsonb_set(b.elem, '{locator}', to_jsonb(%1$L::text), false)
                                        ELSE b.elem
                                    END
                                )
                                || CASE
                                    WHEN jsonb_typeof(b.elem -> 'options') = 'object'
                                     AND lower(coalesce(b.elem -> 'options' ->> 'schemaName', '')) IN ('public', 'honua')
                                    THEN jsonb_build_object(
                                        'options',
                                        jsonb_set(b.elem -> 'options', '{schemaName}', to_jsonb(%2$L::text), false)
                                    )
                                    ELSE '{}'::jsonb
                                END
                                || CASE
                                    WHEN jsonb_typeof(b.elem -> 'metadata') = 'object'
                                     AND lower(coalesce(b.elem -> 'metadata' ->> 'title', '')) IN ('public.features', 'honua.features')
                                    THEN jsonb_build_object(
                                        'metadata',
                                        jsonb_set(b.elem -> 'metadata', '{title}', to_jsonb(%1$L::text), false)
                                    )
                                    ELSE '{}'::jsonb
                                END
                            ELSE b.elem
                        END
                        ORDER BY b.ord
                    )
                    FROM jsonb_array_elements(s.document -> 'storageBindings') WITH ORDINALITY AS b(elem, ord)
                ) AS rewritten_bindings
            FROM %3$I.metadata_v2_snapshots s
            WHERE jsonb_typeof(s.document -> 'storageBindings') = 'array'
              AND jsonb_array_length(s.document -> 'storageBindings') > 0
        )
        UPDATE %3$I.metadata_v2_snapshots s
        SET document = jsonb_set(s.document, '{storageBindings}', c.rewritten_bindings, false)
        FROM candidates c
        WHERE s.environment = c.environment
          AND s.revision = c.revision
          AND c.rewritten_bindings IS DISTINCT FROM (s.document -> 'storageBindings');
    $sql$, target_locator, target_schema, target_schema);

    IF to_regclass(format('%I.%I', target_schema, 'metadata_v2_storage_bindings_idx')) IS NOT NULL THEN
        EXECUTE format($sql$
            UPDATE %2$I.metadata_v2_storage_bindings_idx idx
            SET locator = %1$L
            FROM %2$I.metadata_v2_snapshots s
            CROSS JOIN LATERAL jsonb_array_elements(s.document -> 'storageBindings') AS b(elem)
            WHERE idx.environment = s.environment
              AND idx.revision = s.revision
              AND jsonb_typeof(s.document -> 'storageBindings') = 'array'
              AND b.elem -> 'metadata' ->> 'id' = idx.storage_binding_id
              AND lower(coalesce(idx.locator, '')) IN ('public.features', 'honua.features')
              AND coalesce(b.elem ->> 'locator', '') = %1$L
              AND idx.locator IS DISTINCT FROM %1$L;
        $sql$, target_locator, target_schema);
    END IF;
END
$$;
