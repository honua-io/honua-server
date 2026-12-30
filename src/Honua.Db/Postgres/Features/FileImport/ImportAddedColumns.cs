// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// Layers published through a geometry-family view keep the columns the view selected when it was
// created, so only layers bound to the table itself gain appended columns.
internal static class ImportAddedColumns
{
    internal const string Marker = "honua:import-added";

    // Separates the mark from the comment the column keeps once the mark is cleared.
    internal const string MarkSeparator = "\n";

    internal sealed record TableBeforeImport(PublishedImportLayers.Table Table, IReadOnlySet<string> ColumnsBefore);

    public static async Task<TableBeforeImport> ReadBeforeAppendAsync(
        NpgsqlConnection connection, PublishedImportLayers.Table table, CancellationToken cancellationToken)
        => new(table, await ReadColumnNamesAsync(connection, table, cancellationToken).ConfigureAwait(false));

    // The new table starts without marks. A column still marked here has not become a field yet, so it counts as added.
    public static async Task<TableBeforeImport> ReadBeforeReplaceAsync(
        NpgsqlConnection connection, PublishedImportLayers.Table table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT column_name::text FROM information_schema.columns
            WHERE table_schema = @schema AND table_name = @table
              AND NOT COALESCE(starts_with(
                  col_description(format('%I.%I', table_schema, table_name)::regclass, ordinal_position::int), @marker), false)
            """, connection);
        command.Parameters.AddWithValue("@marker", Marker);
        return new(table, await ReadColumnNamesAsync(command, table, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IReadOnlySet<string>> ReadColumnNamesAsync(
        NpgsqlConnection connection, PublishedImportLayers.Table table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT column_name::text FROM information_schema.columns WHERE table_schema = @schema AND table_name = @table",
            connection);
        return await ReadColumnNamesAsync(command, table, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlySet<string>> ReadColumnNamesAsync(
        NpgsqlCommand command, PublishedImportLayers.Table table, CancellationToken cancellationToken)
    {
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@table", table.Name);
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    // Runs in the transaction that adds the columns, so a column is never left behind without its mark.
    public static async Task MarkIfPublishedAsync(
        NpgsqlTransaction transaction, TableBeforeImport? appended, CancellationToken cancellationToken)
    {
        if (appended is null)
        {
            return;
        }

        var connection = transaction.Connection!;
        var added = (await ReadColumnNamesAsync(connection, appended.Table, cancellationToken).ConfigureAwait(false))
            .Except(appended.ColumnsBefore, StringComparer.Ordinal)
            .ToArray();
        if (added.Length == 0)
        {
            return;
        }

        var layers = await PublishedImportLayers.ReadAsync(transaction, appended.Table, cancellationToken).ConfigureAwait(false);
        if (!layers.Any(static layer => layer.Binding == PublishedImportLayers.Binding.Table))
        {
            return;
        }

        var table = $"{SqlIdentifier.QuoteIdentifier(appended.Table.Schema)}.{SqlIdentifier.QuoteIdentifier(appended.Table.Name)}";
        foreach (var column in added)
        {
            await using var mark = new NpgsqlCommand(
                $"COMMENT ON COLUMN {table}.{SqlIdentifier.QuoteIdentifier(column)} IS '{Marker}'", connection, transaction);
            await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
