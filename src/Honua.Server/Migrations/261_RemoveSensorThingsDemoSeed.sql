-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Removes the synthetic SensorThings station that 059_CreateSensorThings.sql seeded into every database, so a
-- fresh install serves empty collections. Each row is matched on its seeded identity and text, and a Thing,
-- Sensor or ObservedProperty that a customer Datastream still uses is kept.
DELETE FROM $HonuaSchema$.sta_observation
WHERE datastream_id = 1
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
  AND NOT EXISTS (SELECT 1 FROM $HonuaSchema$.sta_datastream WHERE thing_id = 1);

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
