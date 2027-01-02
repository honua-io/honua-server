// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed record LayerSinkColumn(string Name, string TypeName)
{
    public bool AssignedByDestination { get; init; }

    public bool ImportBookkeeping { get; init; }

    public string? ForceDimensionFunction { get; init; }

    public bool IsGeometry => TypeName == "geometry";

    public bool IsJsonb => TypeName == "jsonb";
}

internal sealed class LayerSinkTable
{
    public const string AttributesContainerName = "attributes";

    public required string Schema { get; init; }

    public required string Table { get; init; }

    public required IReadOnlyList<LayerSinkColumn> Columns { get; init; }

    public required string GeometryColumn { get; init; }

    public required int Srid { get; init; }

    public string QualifiedName => $"{SqlIdentifier.QuoteIdentifier(Schema)}.{SqlIdentifier.QuoteIdentifier(Table)}";

    // The sink's own table shape keeps every field in one JSONB document.
    public LayerSinkColumn? AttributesContainer =>
        Columns.FirstOrDefault(column => column.Name == AttributesContainerName && column.IsJsonb);

    // An imported layer keeps its source properties beside the typed columns promoted from them.
    public LayerSinkColumn? PropertiesMirror =>
        Columns.FirstOrDefault(column => column.ImportBookkeeping && column.IsJsonb);

    public IEnumerable<LayerSinkColumn> FieldColumns => Columns.Where(column =>
        !column.IsGeometry
        && !column.AssignedByDestination
        && column != AttributesContainer
        && column != PropertiesMirror);

    public LayerSinkColumn? FindField(string name) => FieldColumns.FirstOrDefault(column => column.Name == name);
}

internal static partial class LayerSinkTableReader
{
    // Read from the catalog tables instead of to_regclass: a session remembers that a name was not found, and
    // waiting for an advisory lock does not make it look again.
    internal const string TableOidSql = """
        (SELECT relation.oid
           FROM pg_catalog.pg_class relation
           JOIN pg_catalog.pg_namespace namespace ON namespace.oid = relation.relnamespace
          WHERE namespace.nspname = @schema::name AND relation.relname = @table::name)
        """;

    private const string ColumnsSql = $"""
        SELECT a.attname, t.typname,
               (a.attidentity <> '' OR a.attgenerated <> ''
                OR COALESCE(pg_get_expr(d.adbin, d.adrelid) LIKE 'nextval(%', false)) AS assigned,
               COALESCE(col_description(a.attrelid, a.attnum) = 'honua:import-bookkeeping:v1', false) AS bookkeeping,
               {GeometryColumnDimension.ForceFunctionSql} AS force_dimension
        FROM pg_attribute a
        JOIN pg_type t ON t.oid = a.atttypid
        LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        WHERE a.attrelid = {TableOidSql}
          AND a.attnum > 0 AND NOT a.attisdropped
        ORDER BY a.attnum
        """;

    private const string SridSql = """
        SELECT srid FROM geometry_columns
        WHERE f_table_schema = @schema AND f_table_name = @table AND f_geometry_column = @column
        """;

    private const string CheckConstraintsSql = $"""
        SELECT pg_get_constraintdef(c.oid)
        FROM pg_constraint c
        WHERE c.conrelid = {TableOidSql}
          AND c.contype = 'c'
        """;

    public static async Task<LayerSinkTable?> ReadAsync(
        NpgsqlTransaction transaction, HonuaLayerSinkRequest request, CancellationToken cancellationToken)
    {
        var columns = await ReadColumnsAsync(transaction, request, cancellationToken).ConfigureAwait(false);
        if (columns.Count == 0)
        {
            return null;
        }

        var geometryColumn = ResolveGeometryColumn(columns, request.GeometryColumn);
        var declaredSrid = await ReadSridAsync(
            transaction, request with { GeometryColumn = geometryColumn }, cancellationToken).ConfigureAwait(false);
        return new LayerSinkTable
        {
            Schema = request.Schema,
            Table = request.Table,
            Columns = columns,
            GeometryColumn = geometryColumn,
            Srid = ResolveSrid(declaredSrid, request.TargetSrid),
        };
    }

    private static async Task<List<LayerSinkColumn>> ReadColumnsAsync(
        NpgsqlTransaction transaction, HonuaLayerSinkRequest request, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ColumnsSql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", request.Schema);
        command.Parameters.AddWithValue("table", request.Table);
        var columns = new List<LayerSinkColumn>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(new LayerSinkColumn(reader.GetString(0), reader.GetString(1))
            {
                AssignedByDestination = reader.GetBoolean(2),
                ImportBookkeeping = reader.GetBoolean(3),
                ForceDimensionFunction = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4),
            });
        }

        return columns;
    }

    private static string ResolveGeometryColumn(List<LayerSinkColumn> columns, string? requested)
    {
        var geometryColumns = columns.Where(column => column.IsGeometry).Select(column => column.Name).ToList();
        if (requested is not null)
        {
            return geometryColumns.Contains(requested)
                ? requested
                : throw new HonuaLayerSinkRejectedException(
                    $"the destination has no geometry column '{requested}'; its geometry columns are: {Describe(geometryColumns)}.");
        }

        return geometryColumns.Count == 1
            ? geometryColumns[0]
            : throw new HonuaLayerSinkRejectedException(
                $"set 'geometryColumn': the destination's geometry columns are: {Describe(geometryColumns)}.");
    }

    private static async Task<int> ReadSridAsync(
        NpgsqlTransaction transaction, HonuaLayerSinkRequest geometry, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SridSql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", geometry.Schema);
        command.Parameters.AddWithValue("table", geometry.Table);
        command.Parameters.AddWithValue("column", geometry.GeometryColumn!);
        var srid = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return srid is int value && value > 0
            ? value
            : await ReadCheckConstraintSridAsync(transaction, geometry, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReadCheckConstraintSridAsync(
        NpgsqlTransaction transaction, HonuaLayerSinkRequest geometry, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CheckConstraintsSql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", geometry.Schema);
        command.Parameters.AddWithValue("table", geometry.Table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var match = SridCheckConstraintRegex().Match(reader.GetString(0));
            if (match.Success
                && string.Equals(match.Groups["col"].Value, geometry.GeometryColumn, StringComparison.Ordinal)
                && int.TryParse(match.Groups["srid"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                && parsed > 0)
            {
                return parsed;
            }
        }

        return 0;
    }

    [GeneratedRegex(@"st_srid\s*\(\s*""?(?<col>[^""\s\)]+)""?\s*\)\s*=\s*(?<srid>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SridCheckConstraintRegex();

    private static int ResolveSrid(int declaredSrid, int? targetSrid)
    {
        if (declaredSrid > 0 && targetSrid is { } requested && requested != declaredSrid)
        {
            throw new HonuaLayerSinkRejectedException(
                $"targetSrid {requested} does not match the destination geometry SRID {declaredSrid}; " +
                "omit targetSrid to write in the destination's SRID.");
        }

        return declaredSrid > 0
            ? declaredSrid
            : targetSrid ?? throw new HonuaLayerSinkRejectedException(
                "the destination geometry column declares no SRID, so 'targetSrid' is required.");
    }

    private static string Describe(List<string> names) => names.Count == 0 ? "none" : string.Join(", ", names);
}
