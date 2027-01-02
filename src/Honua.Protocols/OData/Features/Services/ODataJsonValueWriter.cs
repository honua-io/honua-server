// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal readonly record struct ODataJsonValueWriter(Utf8JsonWriter Writer, ODataNumberEncoding Encoding)
{
    public void WriteObject(IReadOnlyDictionary<string, object?> properties)
    {
        Writer.WriteStartObject();
        foreach (var (name, value) in properties)
        {
            Writer.WritePropertyName(name);
            WriteValue(value);
        }

        Writer.WriteEndObject();
    }

    public void WriteArray(IEnumerable<object?> items)
    {
        Writer.WriteStartArray();
        foreach (var item in items)
        {
            WriteValue(item);
        }

        Writer.WriteEndArray();
    }

    public void WriteInt64(long value)
    {
        if (Encoding == ODataNumberEncoding.Ieee754Compatible)
        {
            Writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
            return;
        }

        Writer.WriteNumberValue(value);
    }

    public void WriteValue(object? value)
    {
        switch (value)
        {
            case null: Writer.WriteNullValue(); break;
            case string text: Writer.WriteStringValue(text); break;
            case bool flag: Writer.WriteBooleanValue(flag); break;
            case int number: Writer.WriteNumberValue(number); break;
            case long number: WriteInt64(number); break;
            case double number: Writer.WriteNumberValue(number); break;
            case float number: Writer.WriteNumberValue(number); break;
            case decimal number: WriteDecimal(number); break;
            case IReadOnlyDictionary<string, object?> properties: WriteObject(properties); break;
            case IEnumerable<object?> items: WriteArray(items); break;
            default: JsonSerializer.Serialize(Writer, value, ODataJsonContext.Default.Object); break;
        }
    }

    private void WriteDecimal(decimal value)
    {
        if (Encoding == ODataNumberEncoding.Ieee754Compatible)
        {
            Writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
            return;
        }

        Writer.WriteNumberValue(value);
    }
}
