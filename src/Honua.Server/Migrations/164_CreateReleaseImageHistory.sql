-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
-- migration-class: expand

CREATE TABLE IF NOT EXISTS honua.release_image_history (
    image_uri TEXT PRIMARY KEY,
    release_version TEXT NOT NULL,
    first_seen_at TIMESTAMPTZ NOT NULL
);
