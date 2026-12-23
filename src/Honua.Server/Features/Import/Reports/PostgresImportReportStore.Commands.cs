// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Serialization;
using Honua.ControlPlane;
using Honua.Core.Features.Import.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Import.Reports;

internal sealed partial class PostgresImportReportStore
{
    private const string ReportColumns =
        "report_id, tenant_id, dataset_schema, dataset_table, physical_table, run_by, source_name, source_kind, "
        + "source_format, load_mode, outcome, started_at, finished_at, rows_read, rows_stored, rows_rejected, "
        + "rows_repaired, categories::text, warnings::text, error_code, error_message, rows_listed, "
        + "row_list_truncated, rejected_rows_truncated, acknowledged_at, acknowledged_by, key_field";

    private sealed record RejectedPage(string ReportId, int After);

    private sealed record RejectedRows(IReadOnlyList<ImportRejectedRow> Rows, int LastEntry);

    private NpgsqlBatchCommand BeginCommand(ImportReport report)
    {
        var command = new NpgsqlBatchCommand(
            $"""
            INSERT INTO {_reports} (report_id, tenant_id, dataset_schema, dataset_table, run_by, source_name,
                source_kind, source_format, load_mode, outcome, started_at)
            VALUES (@report_id, @tenant_id, @dataset_schema, @dataset_table, @run_by, @source_name,
                @source_kind, @source_format, @load_mode, 'running', @started_at)
            ON CONFLICT (report_id) DO UPDATE SET outcome = 'running', started_at = EXCLUDED.started_at,
                finished_at = NULL, rows_read = NULL, rows_stored = 0, rows_rejected = 0, rows_repaired = 0,
                categories = jsonb_build_object(), warnings = '[]'::jsonb, error_code = NULL, error_message = NULL,
                rows_listed = 0, row_list_truncated = FALSE, rejected_rows_truncated = FALSE,
                acknowledged_at = NULL, acknowledged_by = NULL, key_field = NULL
            """);
        command.Parameters.Add(Text("report_id", report.ReportId));
        command.Parameters.Add(Text("tenant_id", report.TenantId));
        command.Parameters.Add(Text("dataset_schema", report.Dataset.Schema));
        command.Parameters.Add(Text("dataset_table", report.Dataset.Table));
        command.Parameters.Add(Text("run_by", report.RunBy));
        command.Parameters.Add(Text("source_name", report.SourceName));
        command.Parameters.Add(Text("source_kind", report.SourceKind));
        command.Parameters.Add(Text("source_format", report.SourceFormat));
        command.Parameters.Add(Text("load_mode", report.LoadMode));
        command.Parameters.Add(Timestamp("started_at", report.StartedAt));
        return command;
    }

    private NpgsqlBatchCommand CompleteCommand(ImportReport report)
    {
        var command = new NpgsqlBatchCommand(
            $"""
            UPDATE {_reports}
            SET outcome = @outcome, finished_at = @finished_at, physical_table = @physical_table, key_field = @key_field,
                rows_read = @rows_read, rows_stored = @rows_stored, rows_rejected = @rows_rejected,
                rows_repaired = @rows_repaired, categories = @categories, warnings = @warnings,
                error_code = @error_code, error_message = @error_message, rows_listed = @rows_listed,
                row_list_truncated = @row_list_truncated, rejected_rows_truncated = @rejected_rows_truncated
            WHERE report_id = @report_id
            """);
        command.Parameters.Add(Text("report_id", report.ReportId));
        command.Parameters.Add(Text("outcome", report.Outcome));
        command.Parameters.Add(Timestamp("finished_at", report.FinishedAt));
        command.Parameters.Add(Text("physical_table", report.Dataset.PhysicalTable));
        command.Parameters.Add(Text("key_field", report.Dataset.KeyField));
        command.Parameters.Add(Integer("rows_read", report.RowsRead));
        command.Parameters.Add(Integer("rows_stored", report.RowsStored));
        command.Parameters.Add(Integer("rows_rejected", report.RowsRejected));
        command.Parameters.Add(Integer("rows_repaired", report.RowsRepaired));
        command.Parameters.Add(Json("categories", SerializeCategories(report)));
        command.Parameters.Add(Json("warnings", SerializeWarnings(report)));
        command.Parameters.Add(Text("error_code", report.ErrorCode));
        command.Parameters.Add(Text("error_message", report.ErrorMessage));
        command.Parameters.Add(Integer("rows_listed", report.RowsListed));
        command.Parameters.Add(new NpgsqlParameter("row_list_truncated", NpgsqlDbType.Boolean) { Value = report.RowListTruncated });
        command.Parameters.Add(new NpgsqlParameter("rejected_rows_truncated", NpgsqlDbType.Boolean) { Value = report.RejectedRowsTruncated });
        return command;
    }

    private NpgsqlBatchCommand RetentionCommand(ImportReport report)
    {
        var command = new NpgsqlBatchCommand(
            $"""
            DELETE FROM {_reports}
            WHERE report_id IN (
                SELECT report_id FROM {_reports}
                WHERE dataset_table = @dataset_table
                  AND dataset_schema IS NOT DISTINCT FROM @dataset_schema
                  AND tenant_id IS NOT DISTINCT FROM @tenant_id
                  AND (outcome <> 'running' OR started_at < now() - interval '7 days')
                ORDER BY started_at DESC, report_id DESC
                OFFSET {KeptPerDataset})
            """);
        command.Parameters.Add(Text("dataset_table", report.Dataset.Table));
        command.Parameters.Add(Text("dataset_schema", report.Dataset.Schema));
        command.Parameters.Add(Text("tenant_id", report.TenantId));
        return command;
    }

    private NpgsqlCommand AppendCommand(NpgsqlConnection connection, ImportReportRowBatch batch)
    {
        var rows = batch.Rows;
        var command = new NpgsqlCommand(
            $"""
            INSERT INTO {_rows} (report_id, entry, source_row, feature_id, category, action, reason, field_name,
                source_properties, source_geometry_wkt)
            SELECT @report_id, listed.entry, listed.source_row, listed.feature_id, listed.category, listed.action, listed.reason,
                listed.field_name, listed.source_properties::json, listed.source_geometry_wkt
            FROM unnest(@entries, @source_rows, @feature_ids, @categories, @actions, @reasons, @fields,
                @properties, @geometries)
                AS listed(entry, source_row, feature_id, category, action, reason, field_name, source_properties,
                    source_geometry_wkt)
            """,
            connection);
        command.Parameters.Add(Text("report_id", batch.ReportId));
        command.Parameters.Add(IntegerArray("entries", rows.Select((_, index) => (int?)(batch.FirstEntry + index))));
        command.Parameters.Add(IntegerArray("source_rows", rows.Select(static row => row.SourceRow)));
        command.Parameters.Add(TextArray("feature_ids", rows.Select(static row => row.FeatureId)));
        command.Parameters.Add(TextArray("categories", rows.Select(static row => (string?)row.Category)));
        command.Parameters.Add(TextArray("actions", rows.Select(static row => (string?)row.Action)));
        command.Parameters.Add(TextArray("reasons", rows.Select(static row => (string?)row.Reason)));
        command.Parameters.Add(TextArray("fields", rows.Select(static row => row.Field)));
        command.Parameters.Add(TextArray("properties", rows.Select(static row => row.SourcePropertiesJson)));
        command.Parameters.Add(TextArray("geometries", rows.Select(static row => row.SourceGeometryWkt)));
        return command;
    }

    private static NpgsqlParameter IntegerArray(string name, IEnumerable<int?> values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = values.ToArray() };

    private static NpgsqlParameter TextArray(string name, IEnumerable<string?> values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values.ToArray() };

    private const string RowFilter = "report_id = @report_id AND (@action::text IS NULL OR action = @action)";

    public Task<ImportReportRowPage> ListRowsAsync(ImportReportRowQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var count = RowCommand(connection, query, $"SELECT count(*) FROM {_rows} WHERE {RowFilter}");
            var total = Convert.ToInt32(await count.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
            await using var page = RowCommand(
                connection,
                query,
                $"""
                SELECT entry, source_row, feature_id, category, action, reason, field_name
                FROM {_rows} WHERE {RowFilter}
                ORDER BY entry OFFSET @offset LIMIT @limit
                """);
            page.Parameters.Add(Integer("offset", query.Offset));
            page.Parameters.Add(Integer("limit", query.Limit));
            var rows = await ReadRowsAsync(page, token).ConfigureAwait(false);
            return new ImportReportRowPage { Rows = rows, Offset = query.Offset, Limit = query.Limit, Total = total };
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    private static NpgsqlCommand RowCommand(NpgsqlConnection connection, ImportReportRowQuery query, string sql)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(Text("report_id", query.ReportId));
        command.Parameters.Add(Text("action", query.Action));
        return command;
    }

    private static async Task<IReadOnlyList<ImportReportRow>> ReadRowsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<ImportReportRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new ImportReportRow
            {
                Entry = reader.GetInt32(0),
                SourceRow = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                FeatureId = reader.IsDBNull(2) ? null : reader.GetString(2),
                Category = reader.GetString(3),
                Action = reader.GetString(4),
                Reason = reader.GetString(5),
                Field = reader.IsDBNull(6) ? null : reader.GetString(6),
            });
        }

        return rows;
    }
}

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class ImportReportStoreJsonContext : JsonSerializerContext;
