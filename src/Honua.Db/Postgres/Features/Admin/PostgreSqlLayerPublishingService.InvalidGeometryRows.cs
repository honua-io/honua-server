// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;

namespace Honua.Db.Postgres.Features.Admin;

// Invalid source geometry does not block a publish; the check names the rows and says what publishing does with them.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private const int ReportedInvalidRowLimit = 10;

    private async Task AddInvalidGeometryCheckAsync(
        SourceRowInspection inspection,
        GeometryHealth? health,
        CancellationToken cancellationToken)
    {
        if (health is not { } value)
        {
            return;
        }

        // The check states its own scope, because a publish response carries it without the sampled-scan check.
        var scope = inspection.Checks.Exists(static check => check.Code == "sampled-scan")
            ? $" in the first {_validationSampleRows.ToString(CultureInfo.InvariantCulture)} rows checked"
            : string.Empty;
        if (value.InvalidGeometryCount == 0)
        {
            inspection.Checks.Add(Pass("invalid-geometries", $"No invalid geometries were found{scope}."));
            return;
        }

        var rows = await InvalidGeometryRowsAsync(inspection, cancellationToken).ConfigureAwait(false) ?? [];
        var outcome = inspection.Request.ManagedStore
            ? "The managed copy stores them repaired: each outer ring and hole is fixed on its own and holes are cut "
                + "from the area they lie in. To keep them as they are, fix them in the source and publish again."
            : "A source-backed layer serves them as stored, so some clients may draw, query or edit them wrongly. "
                + "To have them repaired, publish a managed or editable copy instead, or fix them in the source.";
        var count = value.InvalidGeometryCount.ToString(CultureInfo.InvariantCulture);
        inspection.Checks.Add(Warning(
            "invalid-geometries",
            $"{count} row(s){scope} have invalid geometry. {outcome} {InvalidRowList(rows, value.InvalidGeometryCount)}",
            "0",
            count));
    }

    private static string InvalidRowList(ImmutableArray<string> rows, long invalidCount)
        => rows.IsEmpty
            ? string.Empty
            : $"{(invalidCount > rows.Length ? "First rows" : "Rows")} (key: reason): {string.Join("; ", rows)}.";

    private Task<ImmutableArray<string>?> InvalidGeometryRowsAsync(
        SourceRowInspection inspection,
        CancellationToken cancellationToken)
    {
        var keyColumn = HasRejectedKey(inspection.Checks)
            ? null
            : inspection.TableInfo.Columns.Find(column =>
                string.Equals(column.Name, inspection.PrimaryKeyName, StringComparison.OrdinalIgnoreCase));
        var key = keyColumn is null ? "NULL::text" : $"{SqlIdentifier.QuoteIdentifier(keyColumn.Name)}::text";
        var source = inspection.Source;
        var sql = $"""
            SELECT row_key, ST_IsValidReason(geom)
            FROM (
                SELECT {key} AS row_key, {SqlIdentifier.QuoteIdentifier(source.GeometryColumn!)}::geometry AS geom
                FROM {SqlIdentifier.QuoteIdentifier(source.Schema)}.{SqlIdentifier.QuoteIdentifier(source.Table)}
                LIMIT @sampleRows
            ) sampled
            WHERE NOT ST_IsValid(geom)
            LIMIT @reportedRows;
            """;
        return RunBoundedSourceScanAsync(
            inspection.Connection,
            async transaction =>
            {
                await using var command = BoundedScanCommand(sql, transaction);
                command.Parameters.AddWithValue("sampleRows", _validationSampleRows);
                command.Parameters.AddWithValue("reportedRows", ReportedInvalidRowLimit);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var rows = ImmutableArray.CreateBuilder<string>();
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows.Add($"{(reader.IsDBNull(0) ? "no key" : reader.GetString(0))}: {reader.GetString(1)}");
                }

                return (ImmutableArray<string>?)rows.ToImmutable();
            },
            cancellationToken);
    }
}
