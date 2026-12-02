-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Migration 231 moves the shared managed features table into a non-default Database:Schema
-- and updates managed layers.table_schema rows, but persisted Metadata v2 snapshots taken
-- before the schema switch can still name public.features (or honua.features) in their
-- storageBindings JSON and metadata_v2_storage_bindings_idx sidecar rows.
-- Rewrite only managed-store feature bindings (connectionId absent, sourceBacked not true,
-- carrying the shared features discriminator or managedStore marker) to the configured schema,
-- resolving effective schema and table across options and locator (matching runtime precedence),
-- and rotate snapshot and current ETags so pre-migration writes are rejected.
-- honua:migration-phase contract
-- honua:compatibility-review reason=nodes on a non-default schema already write $HonuaSchema$.features; old nodes must be drained before persisted snapshots are repointed

DO $$
DECLARE
    target_schema text := (SELECT nspname FROM pg_catalog.pg_namespace
        WHERE oid = to_regnamespace('$HonuaSchema$'));
    target_locator text;
    legacy_locator_pattern constant text := '^([^.:/]+\s*\.\s*)?"?\s*(public|honua)\s*"?\s*\.\s*"?\s*features\s*"?$';
    legacy_schema_pattern constant text := '^"?\s*(public|honua)\s*"?$';
    legacy_table_pattern constant text := '^"?\s*features\s*"?$';
    fn record;
    fn_def text;
    updated_def text;
BEGIN
    IF target_schema IS NULL OR target_schema = 'honua' THEN
        RETURN;
    END IF;

    IF to_regclass(format('%I.%I', target_schema, 'metadata_v2_snapshots')) IS NULL THEN
        RETURN;
    END IF;

    -- Rebind moved-table references inside triggers attached to metadata_v2_current (and
    -- sync_metadata_global_id_indexes) before rotating current ETags so a default-to-custom
    -- schema switch does not fail on stale honua.metadata_v2_* paths left by migration 109.
    IF to_regclass(format('%I.%I', target_schema, 'metadata_v2_current')) IS NOT NULL THEN
        FOR fn IN
            SELECT DISTINCT p.oid
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            WHERE p.oid IN (
                    SELECT t.tgfoid
                    FROM pg_catalog.pg_trigger t
                    WHERE t.tgrelid = to_regclass(format('%I.%I', target_schema, 'metadata_v2_current'))
                      AND NOT t.tgisinternal
                )
               OR (n.nspname IN ('honua', target_schema) AND p.proname = 'sync_metadata_global_id_indexes')
        LOOP
            fn_def := pg_catalog.pg_get_functiondef(fn.oid);
            updated_def := regexp_replace(
                fn_def,
                '"?honua"?\.metadata_v2_snapshots\y',
                format('%I.metadata_v2_snapshots', target_schema),
                'gi'
            );
            updated_def := regexp_replace(
                updated_def,
                '"?honua"?\.metadata_v2_current\y',
                format('%I.metadata_v2_current', target_schema),
                'gi'
            );
            IF updated_def IS DISTINCT FROM fn_def THEN
                EXECUTE updated_def;
            END IF;
        END LOOP;
    END IF;

    target_locator := target_schema || '.features';

    EXECUTE format(
        'WITH candidates AS (' ||
        '    SELECT s.environment, s.revision,' ||
        '    (' ||
        '        SELECT jsonb_agg(' ||
        '            CASE' ||
        '                WHEN coalesce(b.elem ->> ''connectionId'', '''') = ''''' ||
        '                 AND lower(coalesce(b.elem ->> ''storageType'', '''')) = ''relational-table''' ||
        '                 AND lower(coalesce(b.elem -> ''options'' ->> ''sourceBacked'', ''false'')) <> ''true''' ||
        '                 AND (' ||
        '                     lower(coalesce(b.elem -> ''options'' ->> ''managedStore'', ''false'')) = ''true''' ||
        '                     OR (' ||
        '                         lower(coalesce(b.elem -> ''options'' ->> ''attributesColumn'', '''')) = ''attributes''' ||
        '                         AND lower(coalesce(b.elem -> ''options'' ->> ''layerDiscriminatorColumn'', '''')) = ''layer_id''' ||
        '                     )' ||
        '                 )' ||
        '                 AND coalesce(' ||
        '                     nullif(btrim(b.elem -> ''options'' ->> ''tableName''), ''''),' ||
        '                     nullif(btrim(b.elem -> ''options'' ->> ''table''), ''''),' ||
        '                     CASE' ||
        '                         WHEN btrim(coalesce(b.elem ->> ''locator'', '''')) <> ''''' ||
        '                          AND btrim(coalesce(b.elem ->> ''locator'', '''')) !~ ''[:/]''' ||
        '                         THEN btrim(regexp_replace(btrim(b.elem ->> ''locator''), ''^.*\.'', ''''))' ||
        '                         ELSE NULL' ||
        '                     END,' ||
        '                     ''''' ||
        '                 ) ~* %6$L' ||
        '                 AND coalesce(' ||
        '                     nullif(btrim(b.elem -> ''options'' ->> ''schemaName''), ''''),' ||
        '                     nullif(btrim(b.elem -> ''options'' ->> ''schema''), ''''),' ||
        '                     CASE' ||
        '                         WHEN btrim(coalesce(b.elem ->> ''locator'', '''')) !~ ''[:/]''' ||
        '                          AND position(''.'' in btrim(coalesce(b.elem ->> ''locator'', ''''))) > 0' ||
        '                         THEN btrim(regexp_replace(regexp_replace(btrim(b.elem ->> ''locator''), ''\.[^.]+$'', ''''), ''^.*\.'', ''''))' ||
        '                         ELSE NULL' ||
        '                     END,' ||
        '                     ''''' ||
        '                 ) ~* %5$L' ||
        '                THEN' ||
        '                    (' ||
        '                        CASE' ||
        '                            WHEN btrim(coalesce(b.elem ->> ''locator'', '''')) !~ ''[:/]''' ||
        '                             AND btrim(coalesce(b.elem ->> ''locator'', '''')) ~* %4$L' ||
        '                            THEN jsonb_set(' ||
        '                                b.elem,' ||
        '                                ''{locator}'',' ||
        '                                to_jsonb(regexp_replace(' ||
        '                                    btrim(b.elem ->> ''locator''),' ||
        '                                    ''"?\s*(public|honua)\s*"?\s*\.\s*"?\s*features\s*"?$'',' ||
        '                                    %1$L,' ||
        '                                    ''i''' ||
        '                                )),' ||
        '                                false' ||
        '                            )' ||
        '                            ELSE b.elem' ||
        '                        END' ||
        '                    )' ||
        '                    || CASE' ||
        '                        WHEN jsonb_typeof(b.elem -> ''options'') = ''object''' ||
        '                         AND (' ||
        '                             btrim(coalesce(b.elem -> ''options'' ->> ''schemaName'', '''')) ~* %5$L' ||
        '                             OR btrim(coalesce(b.elem -> ''options'' ->> ''schema'', '''')) ~* %5$L' ||
        '                         )' ||
        '                        THEN jsonb_build_object(' ||
        '                            ''options'',' ||
        '                            (b.elem -> ''options'')' ||
        '                            || CASE' ||
        '                                WHEN btrim(coalesce(b.elem -> ''options'' ->> ''schemaName'', '''')) ~* %5$L' ||
        '                                THEN jsonb_build_object(''schemaName'', to_jsonb(%2$L::text))' ||
        '                                ELSE ''{}''::jsonb' ||
        '                            END' ||
        '                            || CASE' ||
        '                                WHEN btrim(coalesce(b.elem -> ''options'' ->> ''schema'', '''')) ~* %5$L' ||
        '                                THEN jsonb_build_object(''schema'', to_jsonb(%2$L::text))' ||
        '                                ELSE ''{}''::jsonb' ||
        '                            END' ||
        '                        )' ||
        '                        ELSE ''{}''::jsonb' ||
        '                    END' ||
        '                    || CASE' ||
        '                        WHEN jsonb_typeof(b.elem -> ''metadata'') = ''object''' ||
        '                         AND btrim(coalesce(b.elem -> ''metadata'' ->> ''title'', '''')) !~ ''[:/]''' ||
        '                         AND btrim(coalesce(b.elem -> ''metadata'' ->> ''title'', '''')) ~* %4$L' ||
        '                        THEN jsonb_build_object(' ||
        '                            ''metadata'',' ||
        '                            jsonb_set(' ||
        '                                b.elem -> ''metadata'',' ||
        '                                ''{title}'',' ||
        '                                to_jsonb(regexp_replace(' ||
        '                                    btrim(b.elem -> ''metadata'' ->> ''title''),' ||
        '                                    ''"?\s*(public|honua)\s*"?\s*\.\s*"?\s*features\s*"?$'',' ||
        '                                    %1$L,' ||
        '                                    ''i''' ||
        '                                )),' ||
        '                                false' ||
        '                            )' ||
        '                        )' ||
        '                        ELSE ''{}''::jsonb' ||
        '                    END' ||
        '                ELSE b.elem' ||
        '            END' ||
        '            ORDER BY b.ord' ||
        '        )' ||
        '        FROM jsonb_array_elements(s.document -> ''storageBindings'') WITH ORDINALITY AS b(elem, ord)' ||
        '    ) AS rewritten_bindings' ||
        '    FROM %3$I.metadata_v2_snapshots s' ||
        '    WHERE jsonb_typeof(s.document -> ''storageBindings'') = ''array''' ||
        '      AND jsonb_array_length(s.document -> ''storageBindings'') > 0' ||
        '),' ||
        'rewritten_docs AS (' ||
        '    SELECT s.environment, s.revision,' ||
        '           jsonb_set(s.document, ''{storageBindings}'', c.rewritten_bindings, false) AS new_document' ||
        '    FROM %3$I.metadata_v2_snapshots s' ||
        '    JOIN candidates c ON c.environment = s.environment AND c.revision = s.revision' ||
        '    WHERE c.rewritten_bindings IS DISTINCT FROM (s.document -> ''storageBindings'')' ||
        '),' ||
        'updated_snapshots AS (' ||
        '    UPDATE %3$I.metadata_v2_snapshots s' ||
        '    SET document = r.new_document,' ||
        '        etag = ''"'' || encode(sha256(convert_to(r.new_document::text, ''UTF8'')), ''hex'') || ''"''' ||
        '    FROM rewritten_docs r' ||
        '    WHERE s.environment = r.environment AND s.revision = r.revision' ||
        '    RETURNING s.environment, s.revision, s.etag' ||
        ')' ||
        'UPDATE %3$I.metadata_v2_current cur' ||
        ' SET etag = u.etag' ||
        ' FROM updated_snapshots u' ||
        ' WHERE cur.environment = u.environment AND cur.revision = u.revision',
        target_locator, target_schema, target_schema, legacy_locator_pattern, legacy_schema_pattern, legacy_table_pattern);

    IF to_regclass(format('%I.%I', target_schema, 'metadata_v2_storage_bindings_idx')) IS NOT NULL THEN
        EXECUTE format(
            'UPDATE %2$I.metadata_v2_storage_bindings_idx idx' ||
            ' SET locator = b.elem ->> ''locator''' ||
            ' FROM %2$I.metadata_v2_snapshots s' ||
            ' CROSS JOIN LATERAL jsonb_array_elements(s.document -> ''storageBindings'') AS b(elem)' ||
            ' WHERE idx.environment = s.environment' ||
            '   AND idx.revision = s.revision' ||
            '   AND jsonb_typeof(s.document -> ''storageBindings'') = ''array''' ||
            '   AND b.elem -> ''metadata'' ->> ''id'' = idx.storage_binding_id' ||
            '   AND btrim(coalesce(idx.locator, '''')) !~ ''[:/]''' ||
            '   AND btrim(coalesce(idx.locator, '''')) ~* %3$L' ||
            '   AND b.elem ->> ''locator'' IS NOT NULL' ||
            '   AND idx.locator IS DISTINCT FROM (b.elem ->> ''locator'')',
            target_locator, target_schema, legacy_locator_pattern);
    END IF;
END
$$;
