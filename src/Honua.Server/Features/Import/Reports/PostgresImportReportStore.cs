// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Import.Reports;

// Import reports live in the system database beside the other shared state, so every task serves the
// same report and it survives a restart. Each Dataset keeps its newest KeptPerDataset reports.
internal sealed partial class PostgresImportReportStore(JobStoreDatabase database) : IImportReportStore
{
    internal const int KeptPerDataset = 20;
    private const int RejectedRowPageSize = 100;
    private const int AttentionLimit = 200;

    private readonly string _reports = database.Table("import_reports");
    private readonly string _rows = database.Table("import_report_rows");
    private readonly string _jobs = database.Table("execution_jobs");

    public Task BeginAsync(ImportReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var batch = new NpgsqlBatch(connection);
            var clearRows = new NpgsqlBatchCommand($"DELETE FROM {_rows} WHERE report_id = @report_id");
            clearRows.Parameters.Add(Text("report_id", report.ReportId));
            batch.BatchCommands.Add(clearRows);
            batch.BatchCommands.Add(BeginCommand(report));
            return await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    public Task AppendRowsAsync(ImportReportRowBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Rows.Count == 0)
        {
            return Task.CompletedTask;
        }

        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = AppendCommand(connection, batch);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.NotAfterSend, cancellationToken);
    }

    public Task CompleteAsync(ImportReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var batch = new NpgsqlBatch(connection);
            batch.BatchCommands.Add(CompleteCommand(report));
            batch.BatchCommands.Add(RetentionCommand(report));
            return await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    public Task DeleteAsync(string reportId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"DELETE FROM {_reports} WHERE report_id = @report_id", connection);
            command.Parameters.Add(Text("report_id", reportId));
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    public Task<ImportReport?> GetAsync(string reportId, CancellationToken cancellationToken)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"SELECT {ReportColumns} FROM {_reports} WHERE report_id = @report_id", connection);
            command.Parameters.Add(Text("report_id", reportId));
            var reports = await ReadReportsAsync(command, token).ConfigureAwait(false);
            return reports.Count == 0 ? null : reports[0];
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<IReadOnlyList<ImportReport>> ListForDatasetAsync(ImportReportDatasetQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"""
                SELECT {ReportColumns} FROM {_reports}
                WHERE (dataset_table = @table OR physical_table = @table)
                  AND (@schema::text IS NULL OR dataset_schema IS NULL OR dataset_schema = @schema)
                  AND (@all_tenants OR tenant_id IS NOT DISTINCT FROM @tenant_id)
                ORDER BY started_at DESC
                LIMIT @limit
                """,
                connection);
            command.Parameters.Add(Text("table", query.Table));
            command.Parameters.Add(Text("schema", query.Schema));
            AddScope(command, query.Scope);
            command.Parameters.Add(Integer("limit", query.Limit));
            return await ReadReportsAsync(command, token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    public Task<IReadOnlyList<ImportReport>> ListNeedingAttentionAsync(ImportReportScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"""
                SELECT {ReportColumns} FROM {_reports} report
                WHERE (
                    outcome IN ('failed', 'succeeded-with-issues')
                    OR (outcome = 'running' AND (
                        report.started_at < now() - interval '24 hours'
                        OR EXISTS (
                            SELECT 1 FROM {_jobs} job
                            WHERE job.operation_id = report.report_id
                              AND job.status IN ('Succeeded', 'Failed', 'Cancelled')))))
                  AND acknowledged_at IS NULL
                  AND (@all_tenants OR tenant_id IS NOT DISTINCT FROM @tenant_id)
                  AND NOT EXISTS (
                      SELECT 1 FROM {_reports} later
                      WHERE later.tenant_id IS NOT DISTINCT FROM report.tenant_id
                        AND later.dataset_table = report.dataset_table
                        AND (later.dataset_schema IS NOT DISTINCT FROM report.dataset_schema
                             OR later.dataset_schema IS NULL OR report.dataset_schema IS NULL)
                        AND later.outcome = 'succeeded'
                        AND later.started_at > report.started_at)
                ORDER BY COALESCE(finished_at, started_at) DESC
                LIMIT {AttentionLimit}
                """,
                connection);
            AddScope(command, scope);
            return await ReadReportsAsync(command, token).ConfigureAwait(false);
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    public Task<bool> AcknowledgeAsync(ImportReportAcknowledgement acknowledgement, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acknowledgement);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"""
                UPDATE {_reports}
                SET acknowledged_at = COALESCE(acknowledged_at, @acknowledged_at),
                    acknowledged_by = COALESCE(acknowledged_by, @acknowledged_by)
                WHERE report_id = @report_id
                  AND (
                      outcome IN ('failed', 'succeeded-with-issues')
                      OR (outcome = 'running' AND (
                          started_at < now() - interval '24 hours'
                          OR EXISTS (
                              SELECT 1 FROM {_jobs} job
                              WHERE job.operation_id = report_id
                                AND job.status IN ('Succeeded', 'Failed', 'Cancelled')))))
                """,
                connection);
            command.Parameters.Add(Text("report_id", acknowledgement.ReportId));
            command.Parameters.Add(Timestamp("acknowledged_at", acknowledgement.AcknowledgedAt));
            command.Parameters.Add(Text("acknowledged_by", acknowledgement.AcknowledgedBy));
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    public async IAsyncEnumerable<ImportRejectedRow> ReadRejectedRowsAsync(
        string reportId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var after = 0;
        while (true)
        {
            var page = await ReadRejectedPageAsync(new RejectedPage(reportId, after), cancellationToken).ConfigureAwait(false);
            foreach (var row in page.Rows)
            {
                yield return row;
            }

            if (page.Rows.Count < RejectedRowPageSize)
            {
                yield break;
            }

            after = page.LastEntry;
        }
    }

    private static void AddScope(NpgsqlCommand command, ImportReportScope scope)
    {
        command.Parameters.Add(new NpgsqlParameter("all_tenants", NpgsqlDbType.Boolean) { Value = scope.AllTenants });
        command.Parameters.Add(Text("tenant_id", scope.TenantId));
    }

    private static NpgsqlParameter Text(string name, string? value)
        => new(name, NpgsqlDbType.Text) { Value = value is null ? DBNull.Value : value };

    private static NpgsqlParameter Integer(string name, int? value)
        => new(name, NpgsqlDbType.Integer) { Value = value is { } number ? number : DBNull.Value };

    private static NpgsqlParameter Timestamp(string name, DateTimeOffset? value)
        => new(name, NpgsqlDbType.TimestampTz) { Value = value is { } time ? time.UtcDateTime : DBNull.Value };

    private static NpgsqlParameter Json(string name, string value)
        => new(name, NpgsqlDbType.Jsonb) { Value = value };

    private static string SerializeCategories(ImportReport report)
        => JsonSerializer.Serialize(
            new Dictionary<string, int>(report.Categories, StringComparer.Ordinal),
            ImportReportStoreJsonContext.Default.DictionaryStringInt32);

    private static string SerializeWarnings(ImportReport report)
        => JsonSerializer.Serialize(report.Warnings.ToArray(), ImportReportStoreJsonContext.Default.StringArray);
}
