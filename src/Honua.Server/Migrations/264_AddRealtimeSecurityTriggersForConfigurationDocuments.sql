-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Security-sensitive runtime configuration documents (OIDC providers, client certificate
-- trust stores, embed keys, agent authority ceilings, console shares) live in
-- $HonuaSchema$.configuration_documents. Emit a realtime 'security' policy-changed event
-- whenever one of those security document kinds changes so peer tasks invalidate caches
-- immediately instead of waiting for configuration-generation polling.
CREATE OR REPLACE FUNCTION $HonuaSchema$.realtime_security_configuration_document()
RETURNS TRIGGER LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    security_kinds CONSTANT TEXT[] := ARRAY[
        'oidc-provider',
        'client-certificate-trust',
        'client-certificate-trust-configured',
        'embed-key',
        'agent-authority-ceiling',
        'console-share'
    ];
    changed BOOLEAN := FALSE;
BEGIN
    IF TG_OP = 'TRUNCATE' THEN
        changed := TRUE;
    ELSIF TG_OP = 'DELETE' THEN
        SELECT EXISTS (
            SELECT 1 FROM old_security_rows WHERE kind = ANY(security_kinds)
        ) INTO changed;
    ELSIF TG_OP = 'INSERT' THEN
        SELECT EXISTS (
            SELECT 1 FROM new_security_rows WHERE kind = ANY(security_kinds)
        ) INTO changed;
    ELSE
        SELECT EXISTS (
            SELECT 1 FROM old_security_rows WHERE kind = ANY(security_kinds)
        ) OR EXISTS (
            SELECT 1 FROM new_security_rows WHERE kind = ANY(security_kinds)
        ) INTO changed;
    END IF;

    IF changed THEN
        PERFORM $HonuaSchema$.realtime_append('security', jsonb_build_array(jsonb_build_object(
            'scope_key', '*', 'kind', 'policy-changed',
            'payload', jsonb_build_object('kind', 'policy-changed', 'subject', '*'))));
    END IF;
    RETURN NULL;
END;
$$;

DO $$
DECLARE
    target_relation REGCLASS := to_regclass('$HonuaSchema$.configuration_documents');
    action TEXT;
    relations TEXT;
    trigger_name TEXT;
BEGIN
    IF target_relation IS NULL THEN
        RETURN;
    END IF;

    FOREACH action IN ARRAY ARRAY['INSERT', 'UPDATE', 'DELETE', 'TRUNCATE'] LOOP
        relations := CASE action
            WHEN 'INSERT' THEN 'REFERENCING NEW TABLE AS new_security_rows'
            WHEN 'DELETE' THEN 'REFERENCING OLD TABLE AS old_security_rows'
            WHEN 'UPDATE' THEN 'REFERENCING OLD TABLE AS old_security_rows NEW TABLE AS new_security_rows'
            ELSE '' END;
        trigger_name := 'trg_rt_security_cfg_' || lower(action);
        EXECUTE format(
            'CREATE OR REPLACE TRIGGER %I AFTER %s ON %s %s FOR EACH STATEMENT EXECUTE FUNCTION $HonuaSchema$.realtime_security_configuration_document()',
            trigger_name, action, target_relation, relations);
    END LOOP;
END;
$$;
