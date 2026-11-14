CREATE TABLE IF NOT EXISTS "$HonuaSchema$".tenant_usage_counts (
    tenant_id TEXT COLLATE "C" PRIMARY KEY,
    request_count BIGINT NOT NULL CHECK (request_count >= 0)
);
