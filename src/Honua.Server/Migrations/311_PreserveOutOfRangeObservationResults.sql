-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- JSON numbers have no range limit. One that double precision cannot hold keeps its value in result_json
-- and leaves the numeric projection empty. The function is replaced only where it already exists: a second
-- copy in another schema would make the SensorThings schema authority ambiguous.
DO $$
DECLARE
    function_schema text;
BEGIN
    FOR function_schema IN
        SELECT n.nspname
        FROM pg_catalog.pg_proc p
        JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
        WHERE n.oid IN (to_regnamespace('honua'), to_regnamespace('$HonuaSchema$'))
          AND p.proname = 'sta_synchronize_result'
          AND p.pronargs = 0
    LOOP
        EXECUTE format($definition$
            CREATE OR REPLACE FUNCTION %I.sta_synchronize_result() RETURNS trigger
            LANGUAGE plpgsql AS $body$
            BEGIN
                IF NEW.result_json IS NULL THEN
                    NEW.result_json := to_jsonb(NEW.result);
                ELSIF TG_OP = 'UPDATE' AND NEW.result IS DISTINCT FROM OLD.result AND NEW.result_json IS NOT DISTINCT FROM OLD.result_json THEN
                    NEW.result_json := to_jsonb(NEW.result);
                ELSIF jsonb_typeof(NEW.result_json) = 'number' THEN
                    BEGIN
                        NEW.result := (NEW.result_json #>> '{}')::double precision;
                    EXCEPTION WHEN numeric_value_out_of_range OR invalid_text_representation THEN
                        NEW.result := NULL;
                    END;
                ELSE
                    NEW.result := NULL;
                END IF;
                RETURN NEW;
            END;
            $body$
            $definition$, function_schema);
    END LOOP;
END
$$;
