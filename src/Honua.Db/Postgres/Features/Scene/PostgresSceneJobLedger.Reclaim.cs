// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Scene;

internal sealed partial class PostgresSceneJobLedger
{
    private const string IsOutputServedSql = """
        SELECT EXISTS (
            SELECT 1
            FROM honua.scene_job_ledger l
            JOIN honua.scene_datasets d ON d.asset_storage_prefix = l.storage_prefix
            WHERE l.job_id = @job_id AND d.status = 'active')
        """;

    // A scene that a published job registered keeps its objects while any registry row names them, so a
    // deactivated scene can be reactivated. A job that did not publish keeps them only while an active
    // scene serves them, such as one whose registration committed before the job failed.
    private const string ListUnservedOutputSql = """
        SELECT l.job_id, l.storage_prefix
        FROM honua.scene_job_ledger l
        WHERE l.reclaimed_at IS NULL
          AND l.storage_prefix IS NOT NULL
          AND COALESCE(l.closed_at, l.lease_expires_at) < clock_timestamp() - @grace
          AND NOT EXISTS (
              SELECT 1 FROM honua.scene_datasets d
              WHERE d.asset_storage_prefix = l.storage_prefix
                AND (d.status = 'active' OR l.outcome IS NULL OR l.outcome = 'published'))
        ORDER BY COALESCE(l.closed_at, l.lease_expires_at)
        LIMIT @max_rows
        """;

    private const string MarkReclaimedSql = """
        UPDATE honua.scene_job_ledger
        SET reclaimed_at = clock_timestamp()
        WHERE job_id = @job_id AND reclaimed_at IS NULL
        """;

    public Task<bool> IsOutputServedAsync(Guid jobId, CancellationToken cancellationToken)
        => WithConnectionAsync(
            connection => ReadScalarAsync<bool>(connection, IsOutputServedSql, jobId, cancellationToken),
            cancellationToken);

    public Task<IReadOnlyList<SceneStoredOutput>> ListUnservedOutputAsync(
        TimeSpan grace,
        int maxRows,
        CancellationToken cancellationToken)
        => WithConnectionAsync<IReadOnlyList<SceneStoredOutput>>(
            async connection =>
            {
                await using var command = CreateCommand(
                    connection,
                    ListUnservedOutputSql,
                    new NpgsqlParameter("grace", grace),
                    new NpgsqlParameter("max_rows", maxRows));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var outputs = new List<SceneStoredOutput>();
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    outputs.Add(new SceneStoredOutput(reader.GetGuid(0), reader.GetString(1)));
                }

                return outputs;
            },
            cancellationToken);

    public Task MarkReclaimedAsync(Guid jobId, CancellationToken cancellationToken)
        => WithConnectionAsync(
            async connection =>
            {
                await using var command = CreateCommand(connection, MarkReclaimedSql, new NpgsqlParameter("job_id", jobId));
                return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
}
