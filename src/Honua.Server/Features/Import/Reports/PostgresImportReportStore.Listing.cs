// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Shared.Models;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Import.Reports;

internal sealed partial class PostgresImportReportStore
{
    public Task<ImportListPage> ListImportsAsync(ImportListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = ListImportsCommand(connection, query);
            var entries = await ReadEntriesAsync(command, token).ConfigureAwait(false);
            var shown = entries.Take(query.Limit).ToArray();
            var reports = await ReadReportsByIdAsync(connection, [.. shown.Select(static entry => entry.ImportId)], token).ConfigureAwait(false);
            return new ImportListPage(
                [.. shown.Select(entry => entry with { Report = reports.GetValueOrDefault(entry.ImportId) })],
                entries.Count > query.Limit ? new TimeOrderedCursor(shown[^1].StartedAt, shown[^1].ImportId) : null);
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    // A finished report gives the status, except while its job is active and when the run was stopped: only the job
    // knows whether a stopped run was cancelled, timed out or waits to run again. An import keeps its place in the
    // list when its job starts, so the job's time orders it.
    private string ImportsSql =>
        $"""
        SELECT report.report_id COLLATE "C" AS import_id, COALESCE(job.created_at, report.started_at) AS started_at,
            CASE
                WHEN job.status IN ('{nameof(ExecutionJobStatus.Queued)}', '{nameof(ExecutionJobStatus.Provisioning)}', '{nameof(ExecutionJobStatus.Running)}')
                    OR report.outcome IN ('running', 'cancelled') AND job.status IS NOT NULL THEN job.status
                WHEN report.outcome = 'failed' THEN 'Failed'
                WHEN report.outcome = 'cancelled' THEN 'Cancelled'
                WHEN report.outcome = 'running' THEN
                    CASE WHEN report.started_at < now() - interval '24 hours' THEN 'Failed' ELSE 'Running' END
                ELSE 'Succeeded'
            END AS status
        FROM {_reports} report
        LEFT JOIN {_jobs} job ON job.operation_id = report.report_id
        WHERE @all_tenants OR report.tenant_id IS NOT DISTINCT FROM @tenant_id
        UNION ALL
        SELECT job.operation_id COLLATE "C", job.created_at, job.status
        FROM {_jobs} job
        WHERE job.kind = '{nameof(ExecutionJobKind.FileImport)}'
          AND (@all_tenants OR job.tenant_id IS NOT DISTINCT FROM @tenant_id)
          AND NOT EXISTS (SELECT 1 FROM {_reports} report WHERE report.report_id = job.operation_id)
        """;

    // Import ids are ordered by byte, so that the cursor and the order agree.
    private NpgsqlCommand ListImportsCommand(NpgsqlConnection connection, ImportListQuery query)
    {
        var command = new NpgsqlCommand(
            $"""
            SELECT import_id, started_at, status FROM (
                {ImportsSql}
            ) imports
            WHERE (cardinality(@statuses) = 0 OR status = ANY (@statuses))
              AND (@after_time IS NULL OR (started_at, import_id) < (@after_time, @after_id COLLATE "C"))
            ORDER BY started_at DESC, import_id DESC
            LIMIT @limit
            """,
            connection);
        AddScope(command, query.Scope);
        command.Parameters.AddWithValue("statuses", NpgsqlDbType.Array | NpgsqlDbType.Text, query.Statuses.ToArray());
        command.Parameters.Add(Timestamp("after_time", query.After?.At));
        command.Parameters.Add(Text("after_id", query.After?.Id));
        command.Parameters.Add(Integer("limit", query.Limit + 1));
        return command;
    }

    private static async Task<List<ImportListEntry>> ReadEntriesAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var entries = new List<ImportListEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(new ImportListEntry(reader.GetString(0), reader.GetString(2)) { StartedAt = reader.GetFieldValue<DateTimeOffset>(1) });
        }

        return entries;
    }

    private async Task<Dictionary<string, ImportReport>> ReadReportsByIdAsync(
        NpgsqlConnection connection,
        string[] reportIds,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {ReportColumns} FROM {_reports} WHERE report_id = ANY (@report_ids)", connection);
        command.Parameters.AddWithValue("report_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, reportIds);
        var reports = await ReadReportsAsync(command, cancellationToken).ConfigureAwait(false);
        return reports.ToDictionary(static report => report.ReportId, StringComparer.Ordinal);
    }
}
