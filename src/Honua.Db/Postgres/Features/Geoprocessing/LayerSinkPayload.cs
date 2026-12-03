// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Geoprocessing.Abstractions;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal static class LayerSinkSql
{
    public const string ReservedBatchField = "__pipeline_batch_id";

    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}

// Field values travel as one JSONB object per row holding only the mapped columns, so
// jsonb_populate_record casts each value to its column type by name.
internal sealed class LayerSinkPayload
{
    public required IReadOnlyList<LayerSinkColumn> MappedColumns { get; init; }

    public required string[] FieldValues { get; init; }

    public static LayerSinkPayload Build(LayerSinkTable table, IReadOnlyList<HonuaLayerSinkRow> rows)
    {
        var problems = new SortedSet<string>(StringComparer.Ordinal);
        var mapped = new HashSet<LayerSinkColumn>();
        var values = new string[rows.Count];
        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer);
        for (var i = 0; i < rows.Count; i++)
        {
            using var document = JsonDocument.Parse(rows[i].AttributesJson);
            buffer.Clear();
            writer.Reset();
            writer.WriteStartObject();
            foreach (var field in document.RootElement.EnumerateObject())
            {
                MapField(new FieldMapping(table, field, writer), mapped, problems);
            }

            writer.WriteEndObject();
            writer.Flush();
            values[i] = Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        ThrowIfRejected(problems);
        return new LayerSinkPayload
        {
            MappedColumns = table.FieldColumns.Where(mapped.Contains).ToList(),
            FieldValues = values,
        };
    }

    private sealed record FieldMapping(LayerSinkTable Table, JsonProperty Field, Utf8JsonWriter Writer);

    private static void MapField(FieldMapping mapping, HashSet<LayerSinkColumn> mapped, SortedSet<string> problems)
    {
        var (table, field, writer) = mapping;
        if (field.Name == LayerSinkSql.ReservedBatchField || IsAssignedByDestination(table, field.Name))
        {
            return;
        }

        if (table.FindField(field.Name) is not { } column)
        {
            if (table.AttributesContainer is null)
            {
                problems.Add($"field '{field.Name}' has no matching column in the destination");
            }

            return;
        }

        if (Incompatibility(column, field.Value) is { } reason)
        {
            problems.Add($"field '{field.Name}' {reason}");
            return;
        }

        mapped.Add(column);
        field.WriteTo(writer);
    }

    private static bool IsAssignedByDestination(LayerSinkTable table, string name)
        => table.Columns.Any(column => column.AssignedByDestination && column.Name == name);

    private static string? Incompatibility(LayerSinkColumn column, JsonElement value)
    {
        var compatible = value.ValueKind == JsonValueKind.Null || column.TypeName switch
        {
            "int2" or "int4" or "int8" => IsWholeNumber(value),
            "float4" or "float8" or "numeric" => IsNumber(value),
            "bool" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => true,
        };

        return compatible ? null : $"value {Preview(value)} does not fit column type {column.TypeName}";
    }

    private static bool IsWholeNumber(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.TryGetInt64(out _),
        JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        _ => false,
    };

    private static bool IsNumber(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => true,
        JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out _),
        _ => false,
    };

    private static string Preview(JsonElement value)
    {
        var text = value.GetRawText();
        return text.Length <= 40 ? text : text[..40] + "…";
    }

    private static void ThrowIfRejected(SortedSet<string> problems)
    {
        if (problems.Count > 0)
        {
            throw new HonuaLayerSinkRejectedException(
                "the features do not match the destination layer: " + string.Join("; ", problems) + ".");
        }
    }
}
