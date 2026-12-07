-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Feature creates and updates are recorded as DataCreate and DataUpdate, so DataDelete names only deletes.
-- honua:compatibility-review reason=the event-type check is recreated in the same transaction and only gains values; every existing row still passes, and an older reader maps an unknown event type to AdminAction
ALTER TABLE honua.audit_log
    DROP CONSTRAINT IF EXISTS chk_audit_log_event_type;

ALTER TABLE honua.audit_log
    ADD CONSTRAINT chk_audit_log_event_type CHECK (event_type IN (
        'Authentication','Authorization','AdminAction',
        'ConfigChange','DataExport','DataDelete','DataCreate','DataUpdate'));
