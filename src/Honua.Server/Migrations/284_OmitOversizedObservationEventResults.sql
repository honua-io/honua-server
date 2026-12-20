-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- An observation is stored whatever the size of its result. When one observation's event would
-- exceed the realtime payload limit, the event carries the observation without its result and
-- marks it resultOmitted, so subscribers read the result from the Observation itself.
CREATE OR REPLACE FUNCTION $HonuaSchema$.capture_observation_realtime_events()
RETURNS trigger
LANGUAGE plpgsql
AS $$
DECLARE
    event_scope jsonb := $HonuaSchema$.observation_realtime_scope(TG_TABLE_SCHEMA);
    observation record;
    stream_id bigint;
    batch jsonb := '[]'::jsonb;
    item jsonb;
    candidate jsonb;
    event_payload jsonb;
BEGIN
    FOR observation IN
        SELECT * FROM inserted_observations
        ORDER BY COALESCE(datastream_reference_id, datastream_id), id, phenomenon_time
    LOOP
        IF stream_id IS NOT NULL AND stream_id <> COALESCE(observation.datastream_reference_id, observation.datastream_id) THEN
            PERFORM $HonuaSchema$.append_observation_realtime_batch(event_scope, stream_id, batch);
            batch := '[]'::jsonb;
        END IF;
        stream_id := COALESCE(observation.datastream_reference_id, observation.datastream_id);
        item := $HonuaSchema$.observation_realtime_item(to_jsonb(observation),
            COALESCE(observation.result_json, to_jsonb(observation.result), 'null'::jsonb));
        IF octet_length(jsonb_build_object('scope', event_scope, 'datastreamId', stream_id,
                'observations', jsonb_build_array(item))::text) > 65536 THEN
            item := $HonuaSchema$.observation_realtime_item(to_jsonb(observation), 'null'::jsonb)
                || jsonb_build_object('resultOmitted', true);
        END IF;
        candidate := batch || jsonb_build_array(item);
        event_payload := jsonb_build_object('scope', event_scope, 'datastreamId', stream_id, 'observations', candidate);
        IF jsonb_array_length(batch) > 0 AND (jsonb_array_length(candidate) > 1000 OR octet_length(event_payload::text) > 65536) THEN
            PERFORM $HonuaSchema$.append_observation_realtime_batch(event_scope, stream_id, batch);
            candidate := jsonb_build_array(item);
            event_payload := jsonb_build_object('scope', event_scope, 'datastreamId', stream_id, 'observations', candidate);
        END IF;
        IF octet_length(event_payload::text) > 65536 THEN
            RAISE EXCEPTION 'Observation event payload exceeds 65536 bytes' USING ERRCODE = '54000';
        END IF;
        batch := candidate;
    END LOOP;
    IF jsonb_array_length(batch) > 0 THEN
        PERFORM $HonuaSchema$.append_observation_realtime_batch(event_scope, stream_id, batch);
    END IF;
    RETURN NULL;
END;
$$;
