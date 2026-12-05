-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Saved import reports: one row per import into a Dataset, plus a bounded list of the source rows it
-- rejected or repaired. Rejected rows keep their source attributes and geometry so they can be downloaded,
-- corrected and imported again. The importer keeps the newest reports per Dataset and deletes older ones.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.import_reports (
    report_id              TEXT PRIMARY KEY,
    tenant_id              TEXT NULL,
    dataset_schema         TEXT NULL,
    dataset_table          TEXT NOT NULL,
    physical_table         TEXT NULL,
    run_by                 TEXT NULL,
    source_name            TEXT NOT NULL,
    source_kind            TEXT NOT NULL,
    source_format          TEXT NULL,
    load_mode              TEXT NOT NULL,
    outcome                TEXT NOT NULL CHECK (outcome IN ('running', 'succeeded', 'succeeded-with-issues', 'failed', 'cancelled')),
    started_at             TIMESTAMPTZ NOT NULL,
    finished_at            TIMESTAMPTZ NULL,
    rows_read              INTEGER NULL,
    rows_stored            INTEGER NOT NULL DEFAULT 0,
    rows_rejected          INTEGER NOT NULL DEFAULT 0,
    rows_repaired          INTEGER NOT NULL DEFAULT 0,
    categories             JSONB NOT NULL DEFAULT '{}'::jsonb,
    warnings               JSONB NOT NULL DEFAULT '[]'::jsonb,
    error_code             TEXT NULL,
    error_message          TEXT NULL,
    rows_listed            INTEGER NOT NULL DEFAULT 0,
    row_list_truncated     BOOLEAN NOT NULL DEFAULT FALSE,
    rejected_rows_truncated BOOLEAN NOT NULL DEFAULT FALSE,
    acknowledged_at        TIMESTAMPTZ NULL,
    acknowledged_by        TEXT NULL
);

CREATE INDEX IF NOT EXISTS idx_import_reports_dataset
    ON $HonuaSchema$.import_reports (dataset_table, dataset_schema, started_at DESC);

CREATE INDEX IF NOT EXISTS idx_import_reports_attention
    ON $HonuaSchema$.import_reports (finished_at DESC)
    WHERE outcome IN ('failed', 'succeeded-with-issues') AND acknowledged_at IS NULL;

-- source_properties is json, not jsonb, so the download keeps the source's column order.
CREATE TABLE IF NOT EXISTS $HonuaSchema$.import_report_rows (
    report_id           TEXT NOT NULL REFERENCES $HonuaSchema$.import_reports(report_id) ON DELETE CASCADE,
    entry               INTEGER NOT NULL,
    source_row          INTEGER NULL,
    feature_id          TEXT NULL,
    category            TEXT NOT NULL,
    action              TEXT NOT NULL CHECK (action IN ('rejected', 'repaired')),
    reason              TEXT NOT NULL,
    field_name          TEXT NULL,
    source_properties   JSON NULL,
    source_geometry_wkt TEXT NULL,
    PRIMARY KEY (report_id, entry)
);

COMMENT ON TABLE $HonuaSchema$.import_reports IS 'Saved import reports per Dataset, newest kept, older deleted by the importer.';
COMMENT ON TABLE $HonuaSchema$.import_report_rows IS 'Bounded list of source rows an import rejected or repaired.';
