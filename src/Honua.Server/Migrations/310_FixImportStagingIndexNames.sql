-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Build staging and target import index names via honua.import_index_name so legacy targets
-- of length 49-54 characters keep distinct GiST geometry and GIN properties indexes within 63 bytes.
DO $$
DECLARE
    fn_oid regprocedure;
    fn_def text;
    updated_def text;
BEGIN
    FOREACH fn_oid IN ARRAY ARRAY[
        to_regprocedure('honua.create_import_table(text, text, integer)'),
        to_regprocedure('honua.ensure_import_table(text, text, integer)'),
        to_regprocedure('honua.create_import_staging_table(text, text, integer)'),
        to_regprocedure('honua.swap_import_table(text, text)')
    ]
    LOOP
        IF fn_oid IS NULL THEN
            CONTINUE;
        END IF;

        fn_def := pg_catalog.pg_get_functiondef(fn_oid);
        updated_def := replace(
            replace(
                replace(
                    replace(
                        fn_def,
                        '''idx_'' || staging_name || ''_geometry''',
                        'honua.import_index_name(staging_name, ''geometry'')'
                    ),
                    '''idx_'' || staging_name || ''_properties''',
                    'honua.import_index_name(staging_name, ''properties'')'
                ),
                '''idx_'' || table_name || ''_geometry''',
                'honua.import_index_name(table_name, ''geometry'')'
            ),
            '''idx_'' || table_name || ''_properties''',
            'honua.import_index_name(table_name, ''properties'')'
        );
        IF updated_def IS DISTINCT FROM fn_def THEN
            EXECUTE updated_def;
        END IF;
    END LOOP;
END
$$;
