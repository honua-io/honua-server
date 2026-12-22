// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed record LayerSinkLoad(HonuaLayerSinkRequest Request, IReadOnlyList<HonuaLayerSinkRow> Rows);

// A new destination gets one typed column per feature field, inferred from the values loaded.
internal static class LayerSinkTableCreation
{
    private const string DefaultGeometryColumn = "geom";
    private const string DefaultKeyColumn = "id";
    private const string SourceIdFallbackKeyColumn = "honua_id";
    private const int MaxIdentifierBytes = 63;

    public static async Task CreateAsync(NpgsqlTransaction transaction, LayerSinkLoad load, CancellationToken cancellationToken)
    {
        var (request, rows) = load;
        var srid = request.TargetSrid
            ?? throw new HonuaLayerSinkRejectedException("'targetSrid' is required to create a new destination layer.");
        var geometryColumn = request.GeometryColumn ?? DefaultGeometryColumn;
        var fields = InferFieldTypes(rows, geometryColumn);
        var keyColumn = GeneratedKeyColumn(fields);
        var columns = new StringBuilder();
        foreach (var (name, type) in fields)
        {
            columns.Append(CultureInfo.InvariantCulture, $",\n    {SqlIdentifier.QuoteIdentifier(name)} {type}");
        }

        var geometryColumnSql = BuildGeometryColumnSql(rows, geometryColumn, srid);
        var schema = SqlIdentifier.QuoteIdentifier(request.Schema);
        var sql = $"""
            CREATE SCHEMA IF NOT EXISTS {schema};
            CREATE TABLE {schema}.{SqlIdentifier.QuoteIdentifier(request.Table)} (
                {SqlIdentifier.QuoteIdentifier(keyColumn)} BIGSERIAL PRIMARY KEY,
                {geometryColumnSql}{columns}
            );
            """;
        await using var command = new NpgsqlCommand(
            sql + ImportTableOwnership.MarkSql(request.Schema, request.Table), transaction.Connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string BuildGeometryColumnSql(IReadOnlyList<HonuaLayerSinkRow> rows, string geometryColumn, int srid)
    {
        var quoted = SqlIdentifier.QuoteIdentifier(geometryColumn);
        var sridText = srid.ToString(CultureInfo.InvariantCulture);
        (bool HasZ, bool HasM)? uniform = null;
        foreach (var row in rows)
        {
            if (ReadDimensionMask(row.WellKnownBinary) is not { } mask)
            {
                continue;
            }

            if (uniform is { } existing && existing != mask)
            {
                return $"{quoted} geometry,\n    CHECK (ST_SRID({quoted}) = {sridText})";
            }

            uniform = mask;
        }

        return uniform switch
        {
            (true, true) => $"{quoted} geometry(GeometryZM, {sridText})",
            (true, false) => $"{quoted} geometry(GeometryZ, {sridText})",
            (false, true) => $"{quoted} geometry(GeometryM, {sridText})",
            _ => $"{quoted} geometry(Geometry, {sridText})",
        };
    }

    private static (bool HasZ, bool HasM)? ReadDimensionMask(byte[]? wkb)
    {
        if (wkb is not { Length: >= 5 })
        {
            return null;
        }

        var typeCode = wkb[0] == 1
            ? BitConverter.ToUInt32(wkb, 1)
            : System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(wkb.AsSpan(1, 4));
        var isoDim = (typeCode & 0x0FFFFFFFu) / 1000u;
        return (isoDim is 1 or 3 || (typeCode & 0x80000000u) != 0,
            isoDim is 2 or 3 || (typeCode & 0x40000000u) != 0);
    }

    private static List<(string Name, string Type)> InferFieldTypes(IReadOnlyList<HonuaLayerSinkRow> rows, string geometryColumn)
    {
        var kinds = new Dictionary<string, FieldKind>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            using var document = JsonDocument.Parse(row.AttributesJson);
            foreach (var field in document.RootElement.EnumerateObject())
            {
                kinds[field.Name] = Widen(kinds.GetValueOrDefault(field.Name, FieldKind.Unknown), Classify(field.Value));
            }
        }

        kinds.Remove(LayerSinkSql.ReservedBatchField);
        if (kinds.ContainsKey(geometryColumn)
            || kinds.GetValueOrDefault(LayerSinkTable.AttributesContainerName) == FieldKind.Document
            || kinds.Keys.Any(name => Encoding.UTF8.GetByteCount(name) > MaxIdentifierBytes))
        {
            throw new HonuaLayerSinkRejectedException(
                $"field names must be at most {MaxIdentifierBytes} bytes, must not repeat the geometry column '{geometryColumn}', " +
                $"and an object-valued field must not be named '{LayerSinkTable.AttributesContainerName}'.");
        }

        return kinds.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, ColumnType(pair.Value))).ToList();
    }

    // Source ids are kept as a field; the generated key then takes another name.
    private static string GeneratedKeyColumn(List<(string Name, string Type)> fields)
    {
        if (!fields.Exists(field => field.Name == DefaultKeyColumn))
        {
            return DefaultKeyColumn;
        }

        return fields.Exists(field => field.Name == SourceIdFallbackKeyColumn)
            ? throw new HonuaLayerSinkRejectedException(
                $"fields '{DefaultKeyColumn}' and '{SourceIdFallbackKeyColumn}' leave no name for the destination's generated key.")
            : SourceIdFallbackKeyColumn;
    }

    private enum FieldKind
    {
        Unknown,
        WholeNumber,
        Number,
        MixedNumber,
        Boolean,
        Text,
        Document,
    }

    private static FieldKind Classify(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => FieldKind.Unknown,
        JsonValueKind.Number => value.TryGetInt64(out _) ? FieldKind.WholeNumber : FieldKind.Number,
        JsonValueKind.True or JsonValueKind.False => FieldKind.Boolean,
        JsonValueKind.String => FieldKind.Text,
        _ => FieldKind.Document,
    };

    private static FieldKind Widen(FieldKind current, FieldKind next) => (current, next) switch
    {
        _ when current == next || next == FieldKind.Unknown => current,
        (FieldKind.Unknown, _) => next,
        (FieldKind.WholeNumber, FieldKind.Number) or (FieldKind.Number, FieldKind.WholeNumber) => FieldKind.MixedNumber,
        (FieldKind.MixedNumber, FieldKind.WholeNumber or FieldKind.Number) => FieldKind.MixedNumber,
        _ => FieldKind.Document,
    };

    private static string ColumnType(FieldKind kind) => kind switch
    {
        FieldKind.WholeNumber => "bigint",
        FieldKind.Number => "double precision",
        FieldKind.MixedNumber => "numeric",
        FieldKind.Boolean => "boolean",
        FieldKind.Document => "jsonb",
        _ => "text",
    };
}
