// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Honua.Core.Features.Mcp.Provenance;

public static class McpCanonicalDigest
{
    public const string Prefix = "sha256:";

    private static readonly JsonWriterOptions CanonicalWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    public static string ComputeBytes(ReadOnlySpan<byte> bytes)
        => Prefix + Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string ComputeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return ComputeBytes(Encoding.UTF8.GetBytes(text));
    }

    public static string Compute(JsonElement element)
        => Compute(element, excludedRootProperties: null);

    public static string ComputeExcluding(JsonElement element, IReadOnlySet<string> excludedRootProperties)
    {
        ArgumentNullException.ThrowIfNull(excludedRootProperties);
        return Compute(element, excludedRootProperties);
    }

    public static byte[] CanonicalizeUtf8(JsonElement element, IReadOnlySet<string>? excludedRootProperties = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
        {
            WriteCanonical(writer, element, excludedRootProperties);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static string Compute(JsonElement element, IReadOnlySet<string>? excludedRootProperties)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
        {
            WriteCanonical(writer, element, excludedRootProperties);
        }

        return ComputeBytes(buffer.WrittenSpan);
    }

    private static void WriteCanonical(
        Utf8JsonWriter writer,
        JsonElement element,
        IReadOnlySet<string>? excludedProperties)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteCanonicalObject(writer, element, excludedProperties);
                break;
            case JsonValueKind.Array:
                WriteCanonicalArray(writer, element);
                break;
            case JsonValueKind.Number:
                WriteCanonicalNumber(writer, element);
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                break;
            default:
                throw new InvalidOperationException($"Unsupported JSON value kind '{element.ValueKind}'.");
        }
    }

    private static void WriteCanonicalObject(
        Utf8JsonWriter writer,
        JsonElement obj,
        IReadOnlySet<string>? excludedProperties)
    {
        var properties = new List<JsonProperty>();
        foreach (var property in obj.EnumerateObject())
        {
            if (excludedProperties is not null && excludedProperties.Contains(property.Name))
            {
                continue;
            }

            properties.Add(property);
        }

        properties.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));

        writer.WriteStartObject();
        for (var i = 0; i < properties.Count; i++)
        {
            writer.WritePropertyName(properties[i].Name);
            WriteCanonical(writer, properties[i].Value, excludedProperties: null);
        }

        writer.WriteEndObject();
    }

    private static void WriteCanonicalArray(Utf8JsonWriter writer, JsonElement array)
    {
        writer.WriteStartArray();
        foreach (var item in array.EnumerateArray())
        {
            WriteCanonical(writer, item, excludedProperties: null);
        }

        writer.WriteEndArray();
    }

    private static void WriteCanonicalNumber(Utf8JsonWriter writer, JsonElement number)
    {
        if (number.TryGetInt64(out var int64Value))
        {
            writer.WriteNumberValue(int64Value);
            return;
        }

        if (number.TryGetDouble(out var doubleValue))
        {
            if (!double.IsFinite(doubleValue))
            {
                throw new ArgumentException("Non-finite numbers cannot be canonically hashed.", nameof(number));
            }
        }

        writer.WriteRawValue(number.GetRawText(), skipInputValidation: false);
    }
}
