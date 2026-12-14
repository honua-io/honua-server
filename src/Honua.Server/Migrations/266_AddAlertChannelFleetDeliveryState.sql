-- Copyright (c) Honua Geo Inc. All rights reserved.
-- Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

-- Every dispatcher task shares the per-channel notification window and delivery circuit
-- through this row, so the configured cap and breaker threshold apply to the whole fleet.
ALTER TABLE honua.alert_channel_state
    ADD COLUMN IF NOT EXISTS send_window_started_at TIMESTAMPTZ,
    ADD COLUMN IF NOT EXISTS send_window_count INTEGER NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS consecutive_dead_letters INTEGER NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS circuit_open_until TIMESTAMPTZ;
