-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Feature creates and updates are recorded as DataCreate and DataUpdate, so DataDelete names only deletes.
ALTER TABLE honua.audit_log
    DROP CONSTRAINT IF EXISTS chk_audit_log_event_type;

ALTER TABLE honua.audit_log
    ADD CONSTRAINT chk_audit_log_event_type CHECK (event_type IN (
        'Authentication','Authorization','AdminAction',
        'ConfigChange','DataExport','DataDelete','DataCreate','DataUpdate'));
