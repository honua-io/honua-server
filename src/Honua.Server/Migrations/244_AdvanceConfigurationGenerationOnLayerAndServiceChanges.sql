-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Service and layer registry rows shape responses that every server task caches, so a change to any
-- of them advances the shared configuration generation in the same transaction. The triggers are
-- deferred to commit: a long publish then holds the generation row only while it commits, instead of
-- blocking every other configuration write until its features are copied.
DROP TRIGGER IF EXISTS services_configuration_generation ON $HonuaSchema$.services;
CREATE CONSTRAINT TRIGGER services_configuration_generation AFTER INSERT OR UPDATE OR DELETE
    ON $HonuaSchema$.services DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
    EXECUTE FUNCTION $HonuaSchema$.advance_configuration_generation();

DROP TRIGGER IF EXISTS layers_configuration_generation ON $HonuaSchema$.layers;
CREATE CONSTRAINT TRIGGER layers_configuration_generation AFTER INSERT OR UPDATE OR DELETE
    ON $HonuaSchema$.layers DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
    EXECUTE FUNCTION $HonuaSchema$.advance_configuration_generation();

DROP TRIGGER IF EXISTS service_layers_configuration_generation ON $HonuaSchema$.service_layers;
CREATE CONSTRAINT TRIGGER service_layers_configuration_generation AFTER INSERT OR UPDATE OR DELETE
    ON $HonuaSchema$.service_layers DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
    EXECUTE FUNCTION $HonuaSchema$.advance_configuration_generation();

DROP TRIGGER IF EXISTS layer_fields_configuration_generation ON $HonuaSchema$.layer_fields;
CREATE CONSTRAINT TRIGGER layer_fields_configuration_generation AFTER INSERT OR UPDATE OR DELETE
    ON $HonuaSchema$.layer_fields DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
    EXECUTE FUNCTION $HonuaSchema$.advance_configuration_generation();
