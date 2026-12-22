// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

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

    public static byte[] WriteWkb(NetTopologySuite.Geometries.Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var detector = new OrdinateDetector();
        geometry.Apply(detector);
        return new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: detector.HasZ, emitM: detector.HasM)
            .Write(geometry);
    }

    private sealed class OrdinateDetector : ICoordinateSequenceFilter
    {
        public bool HasZ { get; private set; }

        public bool HasM { get; private set; }

        public bool Done => HasZ && HasM;

        public bool GeometryChanged => false;

        public void Filter(CoordinateSequence seq, int i)
        {
            if (!HasZ && seq.HasZ && !double.IsNaN(seq.GetZ(i)))
            {
                HasZ = true;
            }

            if (!HasM && seq.HasM && !double.IsNaN(seq.GetM(i)))
            {
                HasM = true;
            }
        }
    }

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
        WriteValue(writer, value);
    }

    public static void WriteAttributeWithNullNonFinite(Utf8JsonWriter writer, string name, object? value)
    {
        writer.WritePropertyName(name);
        if ((value is float floatValue && !float.IsFinite(floatValue))
            || (value is double doubleValue && !double.IsFinite(doubleValue)))
        {
            // NaN / +/-Infinity are not valid JSON numbers; write null to preserve numeric column typing.
            writer.WriteNullValue();
            return;
        }

        WriteValue(writer, value);
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        if (TryWriteIntegralValue(writer, value) || TryWriteRealValue(writer, value))
        {
            return;
        }

        switch (value)
        {
            case null or DBNull:
                writer.WriteNullValue();
                break;
            case JsonElement jsonElement:
                jsonElement.WriteTo(writer);
                break;
            case string stringValue:
                writer.WriteStringValue(stringValue);
                break;
            case bool boolValue:
                writer.WriteBooleanValue(boolValue);
                break;
            case DateTime dateTime:
                writer.WriteStringValue(dateTime);
                break;
            case DateTimeOffset dateTimeOffset:
                writer.WriteStringValue(dateTimeOffset);
                break;
            case Guid guid:
                writer.WriteStringValue(guid);
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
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
