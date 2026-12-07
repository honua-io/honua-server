// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FileImport;

// Runs inside the append transaction, before staged rows reach the live table. The typed-value
// functions decide fit exactly as the post-commit backfill will, so the counts match what would
// otherwise have been stored as empty.
internal static class ImportAppendColumnFit
{
    internal sealed record AppendTables(string Schema, string LiveTable, string StagingTable);

    // Rows an upsert writes straight into the live table, as the property documents it stores.
    internal sealed record DirectRows(string Schema, string LiveTable, IReadOnlyList<string> Properties)
    {
        public long FirstFeature { get; init; } = 1;
    }

    private sealed record AppendScope(NpgsqlTransaction Transaction, AppendTables Tables)
    {
        public DirectRows? Direct { get; init; }

        // Fit checks and type changes can read or rewrite the whole table; the server statement timeout bounds them.
        public NpgsqlCommand Command(string sql) => new(sql, Transaction.Connection, Transaction) { CommandTimeout = 0 };
    }

    private const string DirectRowsSource = """
        (SELECT batch_row.properties, batch_row.ordinal + @firstFeature - 1 AS id
         FROM unnest(@rows::jsonb[]) WITH ORDINALITY AS batch_row(properties, ordinal)) AS staged
        """;

    private const int ExampleCount = 3;
    private const int ExampleLength = 40;

    private const string LiveTypedColumnsSql = """
        SELECT column_name::text, data_type::text
        FROM information_schema.columns
        WHERE table_schema = @schema
          AND table_name = @table
          AND honua.import_typed_column_allowed(column_name::text, data_type::text)
        ORDER BY ordinal_position;
        """;

    public static Task<IReadOnlyList<string>> CheckAndWidenAsync(
        NpgsqlTransaction transaction,
        AppendTables tables,
        CancellationToken cancellationToken)
        => CheckAndWidenAsync(new AppendScope(transaction, tables), cancellationToken);

    // Upsert writes batch by batch without a staging table, so each batch is checked before it is written. A
    // batch that widens a column widens it inside its own transaction; only the widening warnings are returned,
    // because the post-commit backfill reports missing-value markers once for the whole import.
    public static async Task<IReadOnlyList<string>> CheckAndWidenDirectRowsAsync(
        NpgsqlTransaction transaction,
        DirectRows rows,
        CancellationToken cancellationToken)
    {
        var scope = new AppendScope(transaction, new AppendTables(rows.Schema, rows.LiveTable, string.Empty)) { Direct = rows };
        return await CheckAndWidenAsync(scope, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> CheckAndWidenAsync(AppendScope scope, CancellationToken cancellationToken)
    {
        var columns = await ReadLiveTypedColumnsAsync(scope, cancellationToken).ConfigureAwait(false);
        if (columns.Count == 0)
        {
            return [];
        }

        var fits = await ReadStagedFitsAsync(scope, columns, cancellationToken).ConfigureAwait(false);
        var plan = AppendColumnFitPlan.From(
            await WithLiveInexactNumbersAsync(scope, fits, cancellationToken).ConfigureAwait(false));
        if (scope.Direct is null)
        {
            plan.ThrowIfRefused();
        }
        else
        {
            plan.ThrowIfDirectWriteRefused();
        }

        if (plan.ColumnsToWidenToDecimal.Count > 0)
        {
            await WidenOrRefuseAsync(scope, plan.ColumnsToWidenToDecimal, cancellationToken).ConfigureAwait(false);
        }

        return scope.Direct is null ? plan.Warnings : plan.WideningWarnings;
    }

    private static async Task<Dictionary<string, string>> ReadLiveTypedColumnsAsync(
        AppendScope scope, CancellationToken cancellationToken)
    {
        await using var command = scope.Command(LiveTypedColumnsSql);
        command.Parameters.AddWithValue("@schema", scope.Tables.Schema);
        command.Parameters.AddWithValue("@table", scope.Tables.LiveTable);
        var columns = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns[reader.GetString(0)] = reader.GetString(1);
        }

        return columns;
    }

    private static async Task<List<AppendColumnFit>> ReadStagedFitsAsync(
        AppendScope scope,
        Dictionary<string, string> columns,
        CancellationToken cancellationToken)
    {
        await using var command = scope.Command(StagedFitSql(scope));
        if (scope.Direct is { } direct)
        {
            command.Parameters.AddWithValue("@rows", NpgsqlDbType.Array | NpgsqlDbType.Text, direct.Properties.ToArray());
            command.Parameters.AddWithValue("@firstFeature", direct.FirstFeature);
        }
        command.Parameters.AddWithValue("@names", columns.Keys.ToArray());
        command.Parameters.AddWithValue("@types", columns.Values.ToArray());
        command.Parameters.AddWithValue("@markers", ImportTypedColumnInference.MissingValueMarkers
            .Select(static marker => marker.ToUpperInvariant())
            .ToArray());
        command.Parameters.AddWithValue("@exampleCount", ExampleCount);
        command.Parameters.AddWithValue("@exampleLength", ExampleLength);
        var fits = new List<AppendColumnFit>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            fits.Add(ReadFit(reader));
        }

        return fits;
    }

    private static AppendColumnFit ReadFit(NpgsqlDataReader reader)
    {
        var featureIds = reader.IsDBNull(6) ? [] : reader.GetFieldValue<long[]>(6);
        var values = reader.IsDBNull(7) ? [] : reader.GetFieldValue<string[]>(7);
        return new AppendColumnFit
        {
            Column = reader.GetString(0),
            PostgresType = reader.GetString(1),
            MissingMarkers = (int)reader.GetInt64(2),
            MissingExample = reader.IsDBNull(3) ? null : reader.GetString(3),
            Misfits = (int)reader.GetInt64(4),
            ExactDecimalMisfits = (int)reader.GetInt64(5),
            Examples = [.. featureIds.Zip(values, static (feature, value) => new AppendMisfitValue(feature, value))],
            InexactNumbers = (int)reader.GetInt64(8)
        };
    }

    private const string CellFitsSql = """
        CASE typed.pg_type
            WHEN 'bigint' THEN honua.import_typed_bigint(staged.properties, typed.name) IS NOT NULL
            WHEN 'double precision' THEN honua.import_typed_double(staged.properties, typed.name) IS NOT NULL
            WHEN 'boolean' THEN honua.import_typed_boolean(staged.properties, typed.name) IS NOT NULL
            WHEN 'date' THEN honua.import_typed_date(staged.properties, typed.name) IS NOT NULL
            WHEN 'timestamp with time zone' THEN honua.import_typed_timestamptz(staged.properties, typed.name) IS NOT NULL
            ELSE honua.import_typed_text(staged.properties, typed.name) IS NOT NULL
        END
        """;

    // A cell fits when its typed value is not empty. Blank text and missing-value markers that do
    // not fit are empty by intent; only markers are counted, since a blank cell was already empty.
    private static string StagedFitSql(AppendScope scope) => $"""
        WITH typed AS (
            SELECT * FROM unnest(@names::text[], @types::text[]) AS typed(name, pg_type)
        ),
        cells AS (
            SELECT typed.name, typed.pg_type, staged.id, staged.properties, cell.value AS cell,
                   {CellFitsSql} AS fits,
                   CASE WHEN jsonb_typeof(cell.value) = 'string' THEN btrim(cell.value #>> ARRAY[]::text[], E' \t\r\n') END AS text_value
            FROM {(scope.Direct is null ? $"{Qualified(scope.Tables.Schema, scope.Tables.StagingTable)} AS staged" : DirectRowsSource)}
            CROSS JOIN LATERAL jsonb_each(staged.properties) AS cell(key, value)
            INNER JOIN typed ON typed.name = cell.key
            WHERE jsonb_typeof(cell.value) <> 'null'
        ),
        judged AS (
            SELECT name, pg_type, id, cell, fits,
                   NOT fits AND coalesce(upper(text_value) = ANY(@markers), false) AS marker,
                   NOT fits AND (text_value IS NULL OR (text_value <> '' AND upper(text_value) <> ALL(@markers))) AS misfit,
                   pg_type = 'bigint' AND honua.import_typed_double(properties, name) IS NOT NULL AS numeric_value,
                   CASE WHEN pg_type = 'bigint' AND honua.import_typed_double(properties, name) IS NOT NULL
                        THEN {InexactSql("cell #>> ARRAY[]::text[]", "honua.import_typed_double(properties, name)")}
                        ELSE false
                   END AS inexact
            FROM cells
        )
        SELECT name, pg_type,
               count(*) FILTER (WHERE marker),
               min(cell #>> ARRAY[]::text[]) FILTER (WHERE marker),
               count(*) FILTER (WHERE misfit),
               count(*) FILTER (WHERE misfit AND numeric_value AND NOT inexact),
               (array_agg(id::bigint ORDER BY id) FILTER (WHERE misfit))[1:@exampleCount],
               (array_agg(left(cell #>> ARRAY[]::text[], @exampleLength) ORDER BY id) FILTER (WHERE misfit))[1:@exampleCount],
               count(*) FILTER (WHERE inexact)
        FROM judged
        GROUP BY name, pg_type;
        """;

    // A whole number survives a decimal (double) column only when its digits do. Writers are held off
    // while the live rows are read, so the values checked are the values the type change converts; the
    // stored documents are read, because the post-commit backfill converts those too.
    private static async Task<IEnumerable<AppendColumnFit>> WithLiveInexactNumbersAsync(
        AppendScope scope,
        List<AppendColumnFit> fits,
        CancellationToken cancellationToken)
    {
        var live = Qualified(scope.Tables.Schema, scope.Tables.LiveTable);
        var candidates = fits.Where(static fit => fit.PostgresType == "bigint" && fit.Misfits > 0).ToArray();
        if (candidates.Length > 0)
        {
            await using var lockTable = scope.Command($"LOCK TABLE {live} IN SHARE ROW EXCLUSIVE MODE");
            await lockTable.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var fit in candidates)
        {
            await using var command = scope.Command($"""
                SELECT count(*) FROM {live}
                WHERE honua.import_typed_double(properties, @column) IS NOT NULL
                  AND {InexactSql("properties ->> @column", "honua.import_typed_double(properties, @column)")}
                """);
            command.Parameters.AddWithValue("@column", fit.Column);
            var inexact = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            fits[fits.IndexOf(fit)] = fit with { InexactNumbers = fit.InexactNumbers + (int)inexact };
        }

        return fits;
    }

    private static string InexactSql(string text, string asDouble) => $"({text})::numeric <> ({asDouble})::numeric";

    private static async Task WidenToDecimalAsync(
        AppendScope scope,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken)
    {
        var viewScope = new GeometryFamilyViews.TableScope
        {
            Connection = scope.Transaction.Connection!,
            Transaction = scope.Transaction,
            Schema = scope.Tables.Schema,
            Table = scope.Tables.LiveTable
        };
        var familyViews = await GeometryFamilyViews.DetachAsync(viewScope, cancellationToken).ConfigureAwait(false);
        var alterations = columns.Select(static column =>
        {
            var quoted = SqlIdentifier.QuoteIdentifier(column);
            return $"ALTER COLUMN {quoted} TYPE double precision USING {quoted}::double precision";
        });
        await using (var command = scope.Command(
            $"ALTER TABLE {Qualified(scope.Tables.Schema, scope.Tables.LiveTable)} {string.Join(", ", alterations)}"))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await GeometryFamilyViews.AttachAsync(viewScope, familyViews, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WidenOrRefuseAsync(
        AppendScope scope,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken)
    {
        try
        {
            await WidenToDecimalAsync(scope, columns, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.DependentObjectsStillExist
            or PostgresErrorCodes.FeatureNotSupported)
        {
            throw new InvalidDataException(
                $"Nothing was {(scope.Direct is null ? "appended" : "written")} because column(s) {string.Join(", ", columns.Select(static column => $"'{column}'"))} would change from whole numbers to decimal numbers, and other database views depend on the table.");
        }
    }

    private static string Qualified(string schema, string table)
        => $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)}";
}
