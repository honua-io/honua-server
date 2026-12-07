-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

ALTER TABLE $HonuaSchema$.form_submission_attachments
    ADD COLUMN IF NOT EXISTS repeat_field_id TEXT,
    ADD COLUMN IF NOT EXISTS repeat_row_id TEXT;

CREATE INDEX IF NOT EXISTS idx_form_submission_attachments_repeat_row
    ON $HonuaSchema$.form_submission_attachments(submission_id, repeat_field_id, repeat_row_id)
    WHERE repeat_field_id IS NOT NULL AND repeat_row_id IS NOT NULL;
