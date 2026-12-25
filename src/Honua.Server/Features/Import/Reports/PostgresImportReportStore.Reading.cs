// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Import.Domain;
using Npgsql;

namespace Honua.Server.Features.Import.Reports;

internal sealed partial class PostgresImportReportStore
{
    public Task<IReadOnlyList<string>> ListRejectedPropertyNamesAsync(string reportId, CancellationToken cancellationToken)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"""
                SELECT name FROM (
                    SELECT property.name, listed.entry, property.position,
                        row_number() OVER (PARTITION BY property.name ORDER BY listed.entry, property.position) AS first_seen
                    FROM {_rows} listed
                    CROSS JOIN LATERAL json_object_keys(listed.source_properties) WITH ORDINALITY AS property(name, position)
                    WHERE listed.report_id = @report_id AND listed.action = 'rejected' AND listed.source_properties IS NOT NULL
                ) named
                WHERE first_seen = 1
                ORDER BY entry, position
                """,
                connection);
            command.Parameters.Add(Text("report_id", reportId));
            var names = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                names.Add(reader.GetString(0));
            }

            return (IReadOnlyList<string>)names;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    private Task<RejectedRows> ReadRejectedPageAsync(RejectedPage page, CancellationToken cancellationToken)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"""
                SELECT entry, source_row, feature_id, reason, field_name, source_properties::text, source_geometry_wkt
                FROM {_rows}
                WHERE report_id = @report_id AND action = 'rejected' AND entry > @after
                ORDER BY entry
                LIMIT {RejectedRowPageSize}
                """,
                connection);
            command.Parameters.Add(Text("report_id", page.ReportId));
            command.Parameters.Add(Integer("after", page.After));
            var rows = new List<ImportRejectedRow>();
            var last = page.After;
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                last = reader.GetInt32(0);
                rows.Add(new ImportRejectedRow
                {
                    SourceRow = NullableInt(reader, 1),
                    FeatureId = NullableText(reader, 2),
                    Reason = reader.GetString(3),
                    Field = NullableText(reader, 4),
                    SourcePropertiesJson = NullableText(reader, 5),
                    SourceGeometryWkt = NullableText(reader, 6),
                });
            }

            return new RejectedRows(rows, last);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    private async Task<IReadOnlyList<ImportReport>> ReadReportsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
        => await SettleAbandonedAsync(
            command.Connection!, await ReadStoredReportsAsync(command, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    private static async Task<List<ImportReport>> ReadStoredReportsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var reports = new List<ImportReport>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            reports.Add(ReadReport(reader) with
            {
                Categories = JsonSerializer.Deserialize(reader.GetString(17), ImportReportStoreJsonContext.Default.DictionaryStringInt32) ?? new Dictionary<string, int>(),
                Warnings = JsonSerializer.Deserialize(reader.GetString(18), ImportReportStoreJsonContext.Default.StringArray) ?? [],
                ErrorCode = NullableText(reader, 19),
                ErrorMessage = NullableText(reader, 20),
                RowsListed = reader.GetInt32(21),
                RowListTruncated = reader.GetBoolean(22),
                RejectedRowsTruncated = reader.GetBoolean(23),
                AcknowledgedAt = NullableTime(reader, 24),
                AcknowledgedBy = NullableText(reader, 25),
            });
        }

        return reports;
    }

    private static ImportReport ReadReport(DbDataReader reader) => new()
    {
        ReportId = reader.GetString(0),
        TenantId = NullableText(reader, 1),
        Dataset = new ImportReportDataset
        {
            Schema = NullableText(reader, 2),
            Table = reader.GetString(3),
            PhysicalTable = NullableText(reader, 4),
            KeyField = NullableText(reader, 26),
        },
        RunBy = NullableText(reader, 5),
        SourceName = reader.GetString(6),
        SourceKind = reader.GetString(7),
        SourceFormat = NullableText(reader, 8),
        LoadMode = reader.GetString(9),
        Outcome = reader.GetString(10),
        StartedAt = reader.GetFieldValue<DateTimeOffset>(11),
        FinishedAt = NullableTime(reader, 12),
        RowsRead = NullableInt(reader, 13),
        RowsStored = reader.GetInt32(14),
        RowsRejected = reader.GetInt32(15),
        RowsRepaired = reader.GetInt32(16),
    };

    private static string? NullableText(DbDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static int? NullableInt(DbDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static DateTimeOffset? NullableTime(DbDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
}
