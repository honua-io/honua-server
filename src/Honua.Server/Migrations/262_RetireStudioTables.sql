-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
-- honua:compatibility-review reason=ADR-0081 retires Studio and saved-map tables after all application readers and writers are removed; zero foreign keys from surviving tables.

-- Forward-only retirement of Studio app-builder, saved-map collaboration,
-- Studio map collaboration, and package draft tables (ADR-0081).
-- Native domain stores (form_packages, form_package_versions, analysis_content_*,
-- console_publications*, mcp_sessions, mcp_requests) have zero foreign keys into
-- these tables and remain intact.

DROP TABLE IF EXISTS $HonuaSchema$.studio_draft_revisions CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.studio_rollback_requests CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.studio_publication_requests CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.studio_content_version_dependencies CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.saved_map_checkpoint_versions CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.saved_map_operations CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.saved_map_operation_log_heads CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.studio_content_versions CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.studio_package_drafts CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.studio_content_items CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.studio_map_comment_messages CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.studio_map_comment_threads CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.studio_map_activity_events CASCADE;
DROP TABLE IF EXISTS $HonuaSchema$.package_drafts CASCADE;

DROP FUNCTION IF EXISTS $HonuaSchema$.require_studio_draft_for_saved_map_operation_log_head() CASCADE;
DROP FUNCTION IF EXISTS $HonuaSchema$.delete_saved_map_operation_log_with_studio_draft() CASCADE;
