-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Keep the highest revision ever issued for each (kind, key) so deleting and recreating a
-- configuration document never reuses an earlier revision number.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.configuration_document_revision_watermarks (
    kind TEXT COLLATE "C" NOT NULL,
    key TEXT COLLATE "C" NOT NULL,
    last_revision BIGINT NOT NULL CHECK (last_revision > 0),
    PRIMARY KEY (kind, key)
);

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

-- Install the trigger before backfilling so concurrent writes cannot slip between the snapshot
-- and trigger activation.
CREATE OR REPLACE TRIGGER configuration_documents_revision_watermark
    BEFORE INSERT OR UPDATE OR DELETE
    ON $HonuaSchema$.configuration_documents FOR EACH ROW
    EXECUTE FUNCTION $HonuaSchema$.assign_configuration_document_revision();

INSERT INTO $HonuaSchema$.configuration_document_revision_watermarks (kind, key, last_revision)
SELECT kind, key, revision
FROM $HonuaSchema$.configuration_documents
ON CONFLICT (kind, key) DO UPDATE
    SET last_revision = GREATEST(
        $HonuaSchema$.configuration_document_revision_watermarks.last_revision,
        EXCLUDED.last_revision);

DO $$
BEGIN
    IF to_regclass('$HonuaSchema$.configuration_document_revisions') IS NOT NULL THEN
        INSERT INTO $HonuaSchema$.configuration_document_revision_watermarks (kind, key, last_revision)
        SELECT kind, key, MAX(document_revision)
        FROM $HonuaSchema$.configuration_document_revisions
        WHERE document_revision IS NOT NULL AND document_revision > 0
        GROUP BY kind, key
        ON CONFLICT (kind, key) DO UPDATE
            SET last_revision = GREATEST(
                $HonuaSchema$.configuration_document_revision_watermarks.last_revision,
                EXCLUDED.last_revision);
    END IF;
END;
$$;
