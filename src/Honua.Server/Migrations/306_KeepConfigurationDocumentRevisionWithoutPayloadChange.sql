-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- A configuration payload is encrypted for one revision of its document. An UPDATE that leaves the
-- payload alone must keep the revision, or the server can no longer decrypt the document.
CREATE OR REPLACE FUNCTION $HonuaSchema$.assign_configuration_document_revision() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    next_revision BIGINT;
BEGIN
    IF TG_OP = 'DELETE' THEN
        INSERT INTO $HonuaSchema$.configuration_document_revision_watermarks (kind, key, last_revision)
        VALUES (OLD.kind, OLD.key, OLD.revision)
        ON CONFLICT (kind, key) DO UPDATE
            SET last_revision = GREATEST(
                $HonuaSchema$.configuration_document_revision_watermarks.last_revision,
                OLD.revision);
        RETURN OLD;
    END IF;

    IF TG_OP = 'INSERT' THEN
        -- Leave the watermark untouched when INSERT ... ON CONFLICT DO NOTHING (or a PK conflict)
        -- skips inserting a duplicate key.
        IF EXISTS (
            SELECT 1 FROM $HonuaSchema$.configuration_documents
            WHERE kind = NEW.kind AND key = NEW.key
        ) THEN
            RETURN NEW;
        END IF;

        INSERT INTO $HonuaSchema$.configuration_document_revision_watermarks (kind, key, last_revision)
        VALUES (NEW.kind, NEW.key, GREATEST(COALESCE(NEW.revision, 1), 1))
        ON CONFLICT (kind, key) DO UPDATE
            SET last_revision = GREATEST(
                $HonuaSchema$.configuration_document_revision_watermarks.last_revision + 1,
                COALESCE(NEW.revision, 1))
        RETURNING last_revision INTO next_revision;

        NEW.revision := next_revision;
        RETURN NEW;
    END IF;

    IF NEW.kind IS DISTINCT FROM OLD.kind OR NEW.key IS DISTINCT FROM OLD.key THEN
        INSERT INTO $HonuaSchema$.configuration_document_revision_watermarks (kind, key, last_revision)
        VALUES (OLD.kind, OLD.key, OLD.revision)
        ON CONFLICT (kind, key) DO UPDATE
            SET last_revision = GREATEST(
                $HonuaSchema$.configuration_document_revision_watermarks.last_revision,
                OLD.revision);

        IF EXISTS (
            SELECT 1 FROM $HonuaSchema$.configuration_documents
            WHERE kind = NEW.kind AND key = NEW.key
        ) THEN
            RETURN NEW;
        END IF;

        INSERT INTO $HonuaSchema$.configuration_document_revision_watermarks (kind, key, last_revision)
        VALUES (NEW.kind, NEW.key, GREATEST(COALESCE(NEW.revision, 1), 1))
        ON CONFLICT (kind, key) DO UPDATE
            SET last_revision = GREATEST(
                $HonuaSchema$.configuration_document_revision_watermarks.last_revision + 1,
                COALESCE(NEW.revision, 1))
        RETURNING last_revision INTO next_revision;

        NEW.revision := next_revision;
        RETURN NEW;
    END IF;

    IF NEW.payload IS NOT DISTINCT FROM OLD.payload THEN
        NEW.revision := OLD.revision;
        RETURN NEW;
    END IF;

    INSERT INTO $HonuaSchema$.configuration_document_revision_watermarks (kind, key, last_revision)
    VALUES (NEW.kind, NEW.key, GREATEST(OLD.revision + 1, COALESCE(NEW.revision, 1)))
    ON CONFLICT (kind, key) DO UPDATE
        SET last_revision = GREATEST(
            $HonuaSchema$.configuration_document_revision_watermarks.last_revision + 1,
            OLD.revision + 1,
            COALESCE(NEW.revision, 1))
    RETURNING last_revision INTO next_revision;

    NEW.revision := next_revision;
    RETURN NEW;
END;
$$;
