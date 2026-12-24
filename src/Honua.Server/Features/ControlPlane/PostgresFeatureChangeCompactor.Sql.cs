// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.ControlPlane;

internal sealed partial class PostgresFeatureChangeCompactor
{
    private const string ReplicasBoundSql = """
        SELECT MIN(
            CASE
                WHEN upload_base_generation > 0 THEN LEAST(last_sync_generation, upload_base_generation)
                ELSE last_sync_generation
            END
        )::BIGINT
        FROM honua.replicas
        """;

    private const string AlertCheckpointBoundSql = """
        SELECT MIN(last_generation)::BIGINT
        FROM honua.alert_worker_checkpoint
        WHERE last_generation > 0
           OR (to_regclass('honua.alert_rules') IS NOT NULL
               AND EXISTS (SELECT 1 FROM honua.alert_rules WHERE is_active = TRUE))
        """;

    private const string OpenVersionsBoundSql = """
        SELECT MIN(common_ancestor_gen)::BIGINT
        FROM honua.gdb_versions
        WHERE state <> 3
        """;

    private const string TemporalCheckpointsBoundSql =
        "SELECT MIN(generation)::BIGINT FROM honua.temporal_checkpoints";

    private const string CompactionBatchSqlTemplate = """
        WITH ranked AS (
            SELECT change_id, layer_id, objectid, operation, generation,
                   ROW_NUMBER() OVER (PARTITION BY layer_id, objectid ORDER BY generation DESC, change_id DESC) AS rn,
                   FIRST_VALUE(operation) OVER (PARTITION BY layer_id, objectid ORDER BY generation DESC, change_id DESC) AS newest_op
            FROM honua.feature_changes
            WHERE generation <= @cutoff
              AND version_id IS NULL
        ),
        to_delete AS (
            SELECT change_id
            FROM ranked
            WHERE rn > 1 OR newest_op = 3
            ORDER BY
                CASE
                    WHEN newest_op = 3 THEN (CASE WHEN operation = 3 THEN 1 ELSE 0 END)
                    ELSE (CASE WHEN operation = 1 THEN 1 ELSE 0 END)
                END ASC,
                generation ASC,
                change_id ASC
            LIMIT @batch_size
        ),
        deleted AS (
            DELETE FROM honua.feature_changes
            WHERE change_id IN (SELECT change_id FROM to_delete)
            RETURNING change_id
        ),
        promoted AS (
            UPDATE honua.feature_changes AS fc
            SET operation = 1{0}
            FROM ranked AS r
            WHERE fc.change_id = r.change_id
              AND r.rn = 1
              AND r.newest_op = 2
              AND NOT EXISTS (
                  SELECT 1
                  FROM ranked AS older
                  WHERE older.layer_id = r.layer_id
                    AND older.objectid = r.objectid
                    AND older.rn > 1
                    AND older.change_id NOT IN (SELECT change_id FROM deleted)
              )
            RETURNING fc.change_id
        )
        SELECT (SELECT COUNT(*) FROM deleted)::INT,
               (SELECT COUNT(*) FROM promoted)::INT
        """;
}
