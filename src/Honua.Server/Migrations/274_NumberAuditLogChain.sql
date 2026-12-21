-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Number audit rows so verification can tell where the chain starts and ends, not only that adjacent rows link.
-- The writer assigns one more than the newest row under the chain lock and binds the number into the row digest.
-- Rows written before this migration keep a null number and their original digest.
ALTER TABLE honua.audit_log
    ADD COLUMN IF NOT EXISTS chain_seq BIGINT;

COMMENT ON COLUMN honua.audit_log.chain_seq IS
    'Position of the row in the audit chain, bound into entry_hash. Null for rows written before rows were numbered.';

-- The append-only rules do not cover TRUNCATE.
CREATE OR REPLACE FUNCTION honua.refuse_audit_log_truncate()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'audit_log is append-only';
END;
$$;

CREATE OR REPLACE TRIGGER audit_log_no_truncate
    BEFORE TRUNCATE ON honua.audit_log
    FOR EACH STATEMENT EXECUTE FUNCTION honua.refuse_audit_log_truncate();
