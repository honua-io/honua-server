// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed record SourceRelationName(string Schema, string Table);

// Reads a source relation's attribute columns from the system catalogs, which cover every relation kind
// geometry_columns lists (tables, views, materialized views, foreign and partitioned tables);
// information_schema.columns omits materialized views. data_type and character_maximum_length follow the
// information_schema definitions. A relation without a primary key reports its first single-column, total,
// plain unique index on an integer column as its key (publishing accepts only integer keys), which is how a
// materialized view is usually keyed.
internal static class SourceRelationColumns
{
    internal const string DataTypeSqlExpression = """
            CASE
                WHEN t.typtype = 'd' THEN
                    CASE
                        WHEN bt.typelem <> 0 AND bt.typlen = -1 THEN 'ARRAY'
                        WHEN nbt.nspname = 'pg_catalog' THEN format_type(t.typbasetype, NULL)
                        ELSE 'USER-DEFINED'
                    END
                WHEN t.typelem <> 0 AND t.typlen = -1 THEN 'ARRAY'
                WHEN nt.nspname = 'pg_catalog' THEN format_type(a.atttypid, NULL)
                ELSE 'USER-DEFINED'
            END
            """;

    private const string Sql = $"""
        SELECT
            a.attname,
            {DataTypeSqlExpression} AS data_type,
            NOT (a.attnotnull OR (t.typtype = 'd' AND t.typnotnull)) AS is_nullable,
            information_schema._pg_char_max_length(
                information_schema._pg_truetypid(a.*, t.*),
                information_schema._pg_truetypmod(a.*, t.*)) AS character_maximum_length,
            coalesce(a.attnum = ANY(relation_key.key_columns), false) AS is_primary_key,
            (a.attname IN ('properties', 'created_at')
                AND col_description(c.oid, a.attnum) = 'honua:import-bookkeeping:v1') IS TRUE AS is_internal_import_column,
            CASE WHEN starts_with(col_description(c.oid, a.attnum), @sourceNamePrefix)
                THEN substr(col_description(c.oid, a.attnum), length(@sourceNamePrefix) + 1)
            END AS source_name,
            information_schema._pg_numeric_precision(
                information_schema._pg_truetypid(a.*, t.*),
                information_schema._pg_truetypmod(a.*, t.*)) AS numeric_precision,
            information_schema._pg_numeric_scale(
                information_schema._pg_truetypid(a.*, t.*),
                information_schema._pg_truetypmod(a.*, t.*)) AS numeric_scale
        FROM pg_catalog.pg_attribute AS a
        JOIN pg_catalog.pg_class AS c ON c.oid = a.attrelid
        JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
        JOIN pg_catalog.pg_type AS t ON t.oid = a.atttypid
        JOIN pg_catalog.pg_namespace AS nt ON nt.oid = t.typnamespace
        LEFT JOIN pg_catalog.pg_type AS bt ON t.typtype = 'd' AND bt.oid = t.typbasetype
        LEFT JOIN pg_catalog.pg_namespace AS nbt ON nbt.oid = bt.typnamespace
        LEFT JOIN LATERAL (
            SELECT (i.indkey::int2[])[0:i.indnkeyatts - 1] AS key_columns
            FROM pg_catalog.pg_index AS i
            WHERE i.indrelid = c.oid
              AND i.indisvalid
              AND (i.indisprimary
                   OR (i.indisunique AND i.indnkeyatts = 1 AND i.indpred IS NULL AND i.indexprs IS NULL
                       AND (SELECT k.atttypid FROM pg_catalog.pg_attribute AS k
                            WHERE k.attrelid = c.oid AND k.attnum = i.indkey[0])
                           IN ('int2'::regtype, 'int4'::regtype, 'int8'::regtype)))
            ORDER BY i.indisprimary DESC, i.indexrelid
            LIMIT 1) AS relation_key ON true
        WHERE n.nspname = @schema
          AND c.relname = @table
          AND c.relkind IN ('r', 'v', 'm', 'f', 'p')
          AND a.attnum > 0
          AND NOT a.attisdropped
          AND has_column_privilege(c.oid, a.attnum, 'SELECT')
          AND coalesce(bt.typname, t.typname) NOT IN ('geometry', 'geography')
        ORDER BY a.attnum;
        """;

    public static NpgsqlCommand CreateCommand(NpgsqlConnection connection, SourceRelationName relation, NpgsqlTransaction? transaction)
    {
        var command = new NpgsqlCommand(Sql, connection, transaction);
        command.Parameters.AddWithValue("schema", relation.Schema);
        command.Parameters.AddWithValue("table", relation.Table);
        command.Parameters.AddWithValue("sourceNamePrefix", ImportSourceNames.CommentPrefix);
        return command;
    }

    public static async Task<List<ColumnInfo>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var columns = new List<ColumnInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var dataType = reader.GetString(1);
            var isDecimal = dataType.Equals("numeric", StringComparison.OrdinalIgnoreCase)
                || dataType.Equals("decimal", StringComparison.OrdinalIgnoreCase);
            columns.Add(new ColumnInfo
            {
                Name = reader.GetString(0),
                DataType = dataType,
                IsNullable = reader.GetBoolean(2),
                MaxLength = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                IsPrimaryKey = reader.GetBoolean(4),
                IsInternalImportColumn = reader.GetBoolean(5),
                SourceName = reader.IsDBNull(6) ? null : reader.GetString(6),
                NumericPrecision = isDecimal && !reader.IsDBNull(7) ? reader.GetInt32(7) : null,
                NumericScale = isDecimal && !reader.IsDBNull(8) ? reader.GetInt32(8) : null
            });
        }

        return columns;
    }
}
