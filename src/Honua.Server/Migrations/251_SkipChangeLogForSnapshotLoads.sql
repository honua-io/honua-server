-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- A layer published from a source table keeps a snapshot of it in the features table for the tile path.
-- Publishing and refreshing that snapshot copies every source row, and replicas, feature history and the
-- realtime feed never read those rows: a source-backed layer cannot be replicated, and its features are
-- served from the source table. A transaction that sets honua.snapshot_load to 'on' therefore writes no
-- per-row change-log entries; every other write is logged as before.
-- honua:compatibility-review reason=each trigger is recreated in the same transaction with its name, events and function unchanged; only the WHEN condition is new
DO $$
DECLARE
    tracked regclass;
BEGIN
    IF to_regprocedure('honua.track_feature_changes()') IS NULL THEN
        RETURN;
    END IF;

    FOR tracked IN
        SELECT trigger.tgrelid::regclass
        FROM pg_trigger AS trigger
        WHERE trigger.tgname = 'trigger_track_feature_changes'
          AND trigger.tgfoid = to_regprocedure('honua.track_feature_changes()')
          AND NOT trigger.tgisinternal
    LOOP
        EXECUTE format('DROP TRIGGER trigger_track_feature_changes ON %s', tracked);
        EXECUTE format(
            'CREATE TRIGGER trigger_track_feature_changes
                AFTER INSERT OR UPDATE OR DELETE ON %s
                FOR EACH ROW
                WHEN (current_setting(''honua.snapshot_load'', true) IS DISTINCT FROM ''on'')
                EXECUTE FUNCTION honua.track_feature_changes()',
            tracked);
    END LOOP;
END $$;
