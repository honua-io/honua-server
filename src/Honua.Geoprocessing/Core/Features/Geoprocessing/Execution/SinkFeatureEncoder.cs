// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal static partial class SinkFeatureEncoder
{
    public const string BatchIdPropertyKey = "__pipeline_batch_id";

    public static string Identifier(string value)
    {
        if (!IdentifierRegex().IsMatch(value))
        {
            throw new TransformInputException(
                $"identifier '{value}' is invalid; identifiers must match ^[A-Za-z_][A-Za-z0-9_]*$ " +
                "(they cannot be parameterized in DDL/DML).");
        }

        return value;
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*\\z")]
    private static partial Regex IdentifierRegex();

    // Sinks transform each geometry from the SRID it carries; without one its coordinates cannot be placed.
    public static int RequireSourceSrid(NetTopologySuite.Geometries.Geometry geometry)
        => geometry.SRID > 0
            ? geometry.SRID
            : throw new TransformInputException(
                "'input' features carry no SRID, so they cannot be transformed into the destination's coordinate system.");

    public static string BuildAttributesJson(IFeature feature, string batchId)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();

            if (feature.Attributes is { } table)
            {
                var names = table.GetNames();
                var values = table.GetValues();
                for (var i = 0; i < names.Length; i++)
                {
                    if (string.Equals(names[i], BatchIdPropertyKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    WriteAttribute(writer, names[i], values[i]);
                }
            }

            // Write the system batch marker last and skip any user-supplied key with the same
            // name so untrusted attributes can never forge or erase batch isolation in JSONB.
            writer.WriteString(BatchIdPropertyKey, batchId);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static void WriteAttribute(Utf8JsonWriter writer, string name, object? value)
    {
        writer.WritePropertyName(name);
        WriteValuePreservingNonFinite(writer, value);
    }

    public static void WriteAttributeWithNullNonFinite(Utf8JsonWriter writer, string name, object? value)
    {
        writer.WritePropertyName(name);
        WriteValueNullingNonFinite(writer, value);
    }

    private static void WriteValuePreservingNonFinite(Utf8JsonWriter writer, object? value)
        => WriteScalarOrComposite(writer, value, WriteValuePreservingNonFinite);

    private static void WriteValueNullingNonFinite(Utf8JsonWriter writer, object? value)
    {
        if ((value is float floatValue && !float.IsFinite(floatValue))
            || (value is double doubleValue && !double.IsFinite(doubleValue)))
        {
            // NaN / +/-Infinity are not valid JSON numbers; write null to preserve numeric column typing.
            writer.WriteNullValue();
            return;
        }

        WriteScalarOrComposite(writer, value, WriteValueNullingNonFinite);
    }

    private static void WriteScalarOrComposite(
        Utf8JsonWriter writer,
        object? value,
        Action<Utf8JsonWriter, object?> writeChild)
    {
        if (TryWriteIntegralValue(writer, value) || TryWriteRealValue(writer, value) || TryWritePrimitiveValue(writer, value))
        {
            return;
        }

        if (TryWriteCompositeValue(writer, value, writeChild))
        {
            return;
        }

        writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
    }

    private static bool TryWritePrimitiveValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null or DBNull: writer.WriteNullValue(); return true;
            case JsonElement jsonElement: jsonElement.WriteTo(writer); return true;
            case JsonNode jsonNode: jsonNode.WriteTo(writer); return true;
            case string stringValue: writer.WriteStringValue(stringValue); return true;
            case byte[] bytes: writer.WriteBase64StringValue(bytes); return true;
            case bool boolValue: writer.WriteBooleanValue(boolValue); return true;
            case DateTime dateTime: writer.WriteStringValue(dateTime); return true;
            case DateTimeOffset dateTimeOffset: writer.WriteStringValue(dateTimeOffset); return true;
            case Guid guid: writer.WriteStringValue(guid); return true;
            default: return false;
        }
    }

    private static bool TryWriteCompositeValue(
        Utf8JsonWriter writer,
        object? value,
        Action<Utf8JsonWriter, object?> writeChild)
    {
        switch (value)
        {
            case IAttributesTable nestedTable:
                WriteAttributesObject(writer, nestedTable, writeChild);
                return true;
            case IDictionary dictionary:
                WriteDictionaryObject(writer, dictionary, writeChild);
                return true;
            case IEnumerable enumerable:
                WriteEnumerableArray(writer, enumerable, writeChild);
                return true;
            default:
                return false;
        }
    }

    private static void WriteAttributesObject(
        Utf8JsonWriter writer,
        IAttributesTable table,
        Action<Utf8JsonWriter, object?> writeChild)
    {
        writer.WriteStartObject();
        foreach (var nestedName in table.GetNames())
        {
            writer.WritePropertyName(nestedName);
            writeChild(writer, table.GetOptionalValue(nestedName));
        }

        writer.WriteEndObject();
    }

    private static void WriteDictionaryObject(
        Utf8JsonWriter writer,
        IDictionary dictionary,
        Action<Utf8JsonWriter, object?> writeChild)
    {
        writer.WriteStartObject();
        foreach (DictionaryEntry entry in dictionary)
        {
            writer.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty);
            writeChild(writer, entry.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteEnumerableArray(
        Utf8JsonWriter writer,
        IEnumerable enumerable,
        Action<Utf8JsonWriter, object?> writeChild)
    {
        writer.WriteStartArray();
        foreach (var item in enumerable)
        {
            writeChild(writer, item);
        }

        writer.WriteEndArray();
    }

    private static bool TryWriteIntegralValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case byte byteValue:
                writer.WriteNumberValue(byteValue);
                return true;
            case sbyte sbyteValue:
                writer.WriteNumberValue(sbyteValue);
                return true;
            case short shortValue:
                writer.WriteNumberValue(shortValue);
                return true;
            case ushort ushortValue:
                writer.WriteNumberValue(ushortValue);
                return true;
            case int intValue:
                writer.WriteNumberValue(intValue);
                return true;
            case uint uintValue:
                writer.WriteNumberValue(uintValue);
                return true;
            case long longValue:
                writer.WriteNumberValue(longValue);
                return true;
            case ulong ulongValue:
                writer.WriteNumberValue(ulongValue);
                return true;
            default:
                return false;
        }
    }

    private static bool TryWriteRealValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case float floatValue when float.IsFinite(floatValue):
                writer.WriteNumberValue(floatValue);
                return true;
            case double doubleValue when double.IsFinite(doubleValue):
                writer.WriteNumberValue(doubleValue);
                return true;
            case decimal decimalValue:
                writer.WriteNumberValue(decimalValue);
                return true;
            default:
                return false;
        }
    }
}
