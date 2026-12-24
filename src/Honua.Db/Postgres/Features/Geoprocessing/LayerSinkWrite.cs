// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Queries.Filters;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed record LayerSinkWrite(NpgsqlTransaction Transaction, LayerSinkTable Table, LayerSinkLoad Load)
{
    private const int ChunkSize = 5000;

    public required LayerSinkPayload Payload { get; init; }

    public IEnumerable<Range> Chunks()
    {
        for (var offset = 0; offset < Load.Rows.Count; offset += ChunkSize)
        {
            yield return new Range(offset, Math.Min(offset + ChunkSize, Load.Rows.Count));
        }
    }

    public NpgsqlCommand CreateCommand(string sql, Range chunk)
    {
        var rows = Load.Rows.Take(chunk).ToArray();
        var command = new NpgsqlCommand(sql, Transaction.Connection, Transaction);
        command.Parameters.Add("wkbs", NpgsqlDbType.Array | NpgsqlDbType.Bytea).Value =
            rows.Select(row => row.WellKnownBinary).ToArray();
        command.Parameters.Add("srids", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value =
            rows.Select(row => row.SourceSrid).ToArray();
        AddFieldParameters(command, chunk);
        return command;
    }

    public NpgsqlCommand CreateFieldsCommand(string sql)
    {
        var command = new NpgsqlCommand(sql, Transaction.Connection, Transaction);
        AddFieldParameters(command, Range.All);
        return command;
    }

    private void AddFieldParameters(NpgsqlCommand command, Range chunk)
    {
        command.Parameters.Add("fieldValues", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value = Payload.FieldValues[chunk];
        command.Parameters.Add("attributes", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value =
            Load.Rows.Take(chunk).Select(row => row.AttributesJson).ToArray();
    }
}

internal static class LayerSinkRowSql
{
    public static string IncomingRows(LayerSinkTable table) => $"""
        unnest(@wkbs, @srids, @fieldValues, @attributes) WITH ORDINALITY AS incoming(wkb, srid, field_values, attributes, ordinal)
        {TypedFields(table)}
        """;

    public static string IncomingFields(LayerSinkTable table) => $"""
        unnest(@fieldValues, @attributes) AS incoming(field_values, attributes)
        {TypedFields(table)}
        """;

    // Field values are cast to their column types by name.
    private static string TypedFields(LayerSinkTable table)
        => $"CROSS JOIN LATERAL jsonb_populate_record(NULL::{table.QualifiedName}, incoming.field_values) AS fields";

    // Geometry is transformed from the SRID each feature carries into the destination's SRID and dimension.
    public static string Geometry(LayerSinkTable table)
        => GeometryColumnDimension.Conform(
            $"ST_Transform(ST_SetSRID(ST_GeomFromWKB(incoming.wkb), incoming.srid), {table.Srid.ToString(CultureInfo.InvariantCulture)})",
            table.Columns.Single(column => column.Name == table.GeometryColumn).ForceDimensionFunction);

    public static string MirroredAttributes => $"(incoming.attributes - {LayerSinkSql.Literal(LayerSinkSql.ReservedBatchField)})";

    public static string Insert(LayerSinkWrite write)
    {
        var table = write.Table;
        var targets = new List<string> { SqlIdentifier.QuoteIdentifier(table.GeometryColumn) };
        var values = new List<string> { Geometry(table) };
        foreach (var column in write.Payload.MappedColumns)
        {
            targets.Add(SqlIdentifier.QuoteIdentifier(column.Name));
            values.Add("fields." + SqlIdentifier.QuoteIdentifier(column.Name));
        }

        if (table.AttributesContainer is { } container)
        {
            targets.Add(SqlIdentifier.QuoteIdentifier(container.Name));
            values.Add("incoming.attributes");
        }

        if (table.PropertiesMirror is { } mirror)
        {
            targets.Add(SqlIdentifier.QuoteIdentifier(mirror.Name));
            values.Add(MirroredAttributes);
        }

        return $"""
            INSERT INTO {table.QualifiedName} ({string.Join(", ", targets)})
            SELECT {string.Join(", ", values)}
            FROM {IncomingRows(table)}
            """;
    }
}
