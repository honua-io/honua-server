// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed class RawPointAttributeWriter(Utf8JsonWriter writer, RawAttributeSelection selection) : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly int TrueValue = (int)GeoServicesAttributeProjection.ToEsriValue(true)!;
    private static readonly int FalseValue = (int)GeoServicesAttributeProjection.ToEsriValue(false)!;
    private readonly JsonEncodedText _objectIdName = JsonEncodedText.Encode(selection.ObjectIdFieldName);
    private byte[]? _rowBuffer;

    public void Dispose() => ReturnBuffer();

    private void ReturnBuffer()
    {
        if (_rowBuffer is { } buffer)
        {
            _rowBuffer = null;
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal void Write(RawGeoServicesFeature feature)
    {
        writer.WriteStartObject("attributes"u8);
        if (!feature.Utf8Attributes.IsEmpty)
        {
            WriteDeclaredAttributes(feature.Utf8Attributes.Span);
        }
        else if (!string.IsNullOrWhiteSpace(feature.AttributesJson))
        {
            WriteDeclaredAttributes(Encode(feature.AttributesJson));
        }

        writer.WritePropertyName(_objectIdName);
        WriteObjectId(feature);
        writer.WriteEndObject();
    }

    private ReadOnlySpan<byte> Encode(string json)
    {
        var length = StrictUtf8.GetByteCount(json);
        if (_rowBuffer is null || _rowBuffer.Length < length)
        {
            ReturnBuffer();
            _rowBuffer = ArrayPool<byte>.Shared.Rent(length);
        }

        StrictUtf8.GetBytes(json, _rowBuffer);
        return _rowBuffer.AsSpan(0, length);
    }

    private void WriteDeclaredAttributes(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        reader.Read();
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            WriteProperties(ref reader, json);
        }
        else
        {
            reader.Skip();
        }

        // Read past the root so trailing data still fails the entire query.
        reader.Read();
    }

    private void WriteProperties(ref Utf8JsonReader reader, ReadOnlySpan<byte> json)
    {
        var ordinal = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (selection.Choose(ref reader, ordinal++) is not { } choice)
            {
                reader.Skip();
                continue;
            }

            RawAttributeSelection.WriteName(writer, reader.ValueSpan, choice);
            reader.Read();
            WriteValue(ref reader, choice.TemporalType, json);
        }
    }

    private void WriteValue(
        ref Utf8JsonReader reader,
        MetadataV2FieldType? temporalType,
        ReadOnlySpan<byte> json)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.True:
            case JsonTokenType.False:
                writer.WriteNumberValue(reader.GetBoolean() ? TrueValue : FalseValue);
                return;
            case JsonTokenType.Null:
                writer.WriteNullValue();
                return;
            case JsonTokenType.StartObject:
            case JsonTokenType.StartArray:
                WriteStructuredValue(ref reader, json);
                return;
        }

        if (temporalType is null)
        {
            WriteScalar(ref reader);
        }
        else if (temporalType is MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset)
        {
            WriteTimestamp(ref reader);
        }
        else
        {
            WriteConvertedValue(ref reader, temporalType.Value);
        }
    }

    private void WriteStructuredValue(ref Utf8JsonReader reader, ReadOnlySpan<byte> json)
    {
        // GeoServices projects a complete object or array as its original JSON text.
        var start = (int)reader.TokenStartIndex;
        reader.Skip();
        var value = json[start..(int)reader.BytesConsumed];
        if (!Utf8.IsValid(value))
        {
            throw new InvalidOperationException("The attribute contains invalid UTF-8.");
        }

        writer.WriteStringValue(value);
    }

    private void WriteTimestamp(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetInt64(out var milliseconds))
            {
                writer.WriteNumberValue(milliseconds);
            }
            else
            {
                WriteScalar(ref reader);
            }

            return;
        }

        if (ReadWholeSecondEpoch(ref reader) is { } wholeSecondEpoch)
        {
            writer.WriteNumberValue(wholeSecondEpoch);
            return;
        }

        const int MaxStackChars = 64;
        Span<char> buffer = stackalloc char[MaxStackChars];
        ReadOnlySpan<char> text = reader.ValueSpan.Length <= buffer.Length
            ? buffer[..reader.CopyString(buffer)]
            : reader.GetString();
        if (GeoServicesFieldConventions.TryParseDateStringToEpochMilliseconds(text, out var epoch))
        {
            writer.WriteNumberValue(epoch);
        }
        else
        {
            writer.WriteStringValue(text);
        }
    }

    internal static long? ReadWholeSecondEpoch(ref Utf8JsonReader reader)
    {
        // The shared parser assumes UTC for missing zones and can round fractional seconds.
        var raw = reader.ValueSpan;
        var explicitZone = raw.Length switch
        {
            20 => raw[19] == 'Z',
            25 => raw[19] is (byte)'+' or (byte)'-' && raw[22] == ':',
            _ => false
        };
        return explicitZone && !reader.ValueIsEscaped
            && raw[10] == 'T' && raw[13] == ':' && raw[16] == ':'
            && reader.TryGetDateTimeOffset(out var timestamp)
                ? timestamp.ToUnixTimeMilliseconds()
                : null;
    }

    private void WriteConvertedValue(ref Utf8JsonReader reader, MetadataV2FieldType type)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var value = document.RootElement;
        if (GeoServicesFieldConventions.TryConvertTemporalValue(value, type, out var converted))
        {
            JsonSerializer.Serialize(writer, converted, FeatureServerJsonContext.Default.Object);
        }
        else
        {
            value.WriteTo(writer);
        }
    }

    private void WriteScalar(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            // Only the validated number token can be copied without changing precision or exponent notation.
            writer.WriteRawValue(reader.ValueSpan, skipInputValidation: true);
        }
        else if (reader.ValueIsEscaped)
        {
            WriteEscapedString(ref reader);
        }
        else
        {
            writer.WriteStringValue(reader.ValueSpan);
        }
    }

    private void WriteEscapedString(ref Utf8JsonReader reader)
    {
        const int MaxStackBytes = 256;
        if (reader.ValueSpan.Length > MaxStackBytes)
        {
            writer.WriteStringValue(reader.GetString());
            return;
        }

        Span<byte> buffer = stackalloc byte[MaxStackBytes];
        writer.WriteStringValue(buffer[..reader.CopyString(buffer)]);
    }

    private void WriteObjectId(RawGeoServicesFeature feature)
    {
        if (string.IsNullOrWhiteSpace(feature.PublicIdJson))
        {
            writer.WriteNumberValue(feature.Id);
            return;
        }

        var reader = new Utf8JsonReader(Encode(feature.PublicIdJson));
        reader.Read();
        if (reader.TokenType is JsonTokenType.Number or JsonTokenType.String)
        {
            WriteScalar(ref reader);
        }
        else
        {
            reader.Skip();
            writer.WriteNumberValue(feature.Id);
        }

        reader.Read();
    }
}
