-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Removes the synthetic SensorThings station that 059_CreateSensorThings.sql seeded into every database, so a
-- fresh install serves empty collections. Only the 48 seeded Observations are matched, on their id and generated
-- value, and each entity is matched on its seeded identity and text. An entity that customer data still uses is
-- kept: a Datastream with other Observations, or a Thing, Sensor or ObservedProperty that a Datastream, Location
-- link or HistoricalLocation still names.
DELETE FROM $HonuaSchema$.sta_observation
WHERE datastream_id = 1
  AND id BETWEEN 1 AND 48
  AND feature_of_interest_id IS NULL
  AND result_time = phenomenon_time
  AND abs(result - (15.0 + 10.0 * sin(id::double precision))) < 1e-9
  AND EXISTS (
      SELECT 1 FROM $HonuaSchema$.sta_datastream demo
      WHERE demo.id = 1
        AND demo.name = 'Demo Air Temperature'
        AND demo.description = 'Synthetic air-temperature datastream for the SensorThings Phase 1 demo');

DELETE FROM $HonuaSchema$.sta_datastream
WHERE id = 1
  AND name = 'Demo Air Temperature'
  AND description = 'Synthetic air-temperature datastream for the SensorThings Phase 1 demo'
  AND NOT EXISTS (SELECT 1 FROM $HonuaSchema$.sta_observation WHERE datastream_id = 1);

DELETE FROM $HonuaSchema$.sta_thing
WHERE id = 1
  AND name = 'Demo Air Quality Station'
  AND description = 'Synthetic air-quality monitoring station for the SensorThings Phase 1 demo'
  AND NOT EXISTS (SELECT 1 FROM $HonuaSchema$.sta_datastream WHERE thing_id = 1)
  AND NOT EXISTS (SELECT 1 FROM $HonuaSchema$.sta_thing_location WHERE thing_id = 1)
  AND NOT EXISTS (SELECT 1 FROM $HonuaSchema$.sta_historical_location WHERE thing_id = 1);

DELETE FROM $HonuaSchema$.sta_sensor
WHERE id = 1
  AND name = 'Demo Thermometer'
  AND description = 'Synthetic temperature sensor'
  AND NOT EXISTS (SELECT 1 FROM $HonuaSchema$.sta_datastream WHERE sensor_id = 1);

DELETE FROM $HonuaSchema$.sta_observed_property
WHERE id = 1
  AND name = 'Air Temperature'
  AND definition = 'http://mmisw.org/ont/cf/parameter/air_temperature'
  AND description = 'Ambient air temperature'
  AND NOT EXISTS (SELECT 1 FROM $HonuaSchema$.sta_datastream WHERE observed_property_id = 1);
