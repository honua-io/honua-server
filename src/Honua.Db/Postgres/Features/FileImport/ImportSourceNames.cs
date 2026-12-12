// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// A source property stored under a column-safe name keeps its original spelling in the column's comment, so a
// published field offers it as alias and title. A column an append marked for publishing keeps the mark first, and
// the spelling follows it. A column that already carries another comment keeps that comment.
internal static class ImportSourceNames
{
    internal const string CommentPrefix = "honua:source-name:";

    private const string CommentStatementsSql = """
        SELECT format(
            'COMMENT ON COLUMN %I.%I.%I IS %L',
            n.nspname, c.relname, a.attname,
            coalesce(existing.comment || @markSeparator, '') || @prefix || renamed.source)
        FROM unnest(@sources::text[], @published::text[]) AS renamed(source, published)
        JOIN pg_catalog.pg_namespace AS n ON n.nspname = @schema
        JOIN pg_catalog.pg_class AS c ON c.relnamespace = n.oid AND c.relname = @table
        JOIN pg_catalog.pg_attribute AS a ON a.attrelid = c.oid AND a.attname = renamed.published AND NOT a.attisdropped
        CROSS JOIN LATERAL (SELECT col_description(c.oid, a.attnum) AS comment) AS existing
        WHERE existing.comment IS NULL OR existing.comment = @marker
        """;

    internal sealed record RenamedColumns(string Schema, string Table, IReadOnlyList<(string Source, string Published)> Names);

    public static async Task RecordAsync(NpgsqlConnection connection, RenamedColumns renamed, CancellationToken cancellationToken)
    {
        if (renamed.Names.Count == 0)
        {
            return;
        }

        var statements = new List<string>(renamed.Names.Count);
        await using (var select = new NpgsqlCommand(CommentStatementsSql, connection))
        {
            select.Parameters.AddWithValue("prefix", CommentPrefix);
            select.Parameters.AddWithValue("marker", ImportAddedColumns.Marker);
            select.Parameters.AddWithValue("markSeparator", ImportAddedColumns.MarkSeparator);
            select.Parameters.AddWithValue("sources", renamed.Names.Select(static pair => pair.Source).ToArray());
            select.Parameters.AddWithValue("published", renamed.Names.Select(static pair => pair.Published).ToArray());
            select.Parameters.AddWithValue("schema", renamed.Schema);
            select.Parameters.AddWithValue("table", renamed.Table);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                statements.Add(reader.GetString(0));
            }
        }

        if (statements.Count == 0)
        {
            return;
        }

        await using var comment = new NpgsqlCommand(string.Join(";\n", statements), connection);
        await comment.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
