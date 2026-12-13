// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// A retry of the same request has the same fingerprint; any change to the edits or the inputs that shape the write does not.
// Attribute values keep their JSON type, because the edit validator treats the number 7 and the string "7" differently.
internal static class ApplyEditsRequestFingerprint
{
    private static readonly FeatureServerJsonContext GeometryContext = new(
        new JsonSerializerOptions(FeatureServerJsonContext.Default.Options)
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        });

    // Credentials and the output format do not change the write, and a client may refresh its token between retries.
    private static readonly HashSet<string> ParametersOutsideTheWrite = new(StringComparer.OrdinalIgnoreCase) { "token", "f" };

    public static string Of(ApplyEditsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Hash(writer => WriteRequest(writer, request));
    }

    // A service-level request with rollbackOnFailure=true is one atomic write, so every layer carries the fingerprint of the whole request.
    public static string Of(ApplyEditsRequest sharedOptions, IReadOnlyList<ServiceLayerEdits> layers)
    {
        ArgumentNullException.ThrowIfNull(sharedOptions);
        ArgumentNullException.ThrowIfNull(layers);
        return Hash(writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("options");
            WriteRequest(writer, sharedOptions);
            writer.WriteStartArray("layers");
            foreach (var layer in layers)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", layer.Id);
                WriteFeatures(writer, "adds", layer.Adds);
                WriteFeatures(writer, "updates", layer.Updates);
                WriteDeletes(writer, layer.Deletes);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    // For writes the server derives from the client's parameters, such as a filtered delete, append or calculate.
    // The operation is part of the fingerprint, so a receipt of one operation never replays for another.
    public static string Of(
        string operation,
        IEnumerable<KeyValuePair<string, StringValues>> parameters,
        ApplyEditsRequest? request = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return Hash(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", operation);
            writer.WriteStartObject("parameters");
            foreach (var (name, values) in parameters
                .Where(static pair => !ParametersOutsideTheWrite.Contains(pair.Key))
                .Select(static pair => (Name: pair.Key.ToUpperInvariant(), pair.Value))
                .OrderBy(static pair => pair.Name, StringComparer.Ordinal))
            {
                writer.WriteStartArray(name);
                foreach (var value in values)
                {
                    writer.WriteStringValue(value);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
            if (request is not null)
            {
                writer.WritePropertyName("request");
                WriteRequest(writer, request);
            }

            writer.WriteEndObject();
        });
    }

    private static string Hash(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void WriteRequest(Utf8JsonWriter writer, ApplyEditsRequest request)
    {
        writer.WriteStartObject();
        WriteFeatures(writer, "adds", request.Adds);
        WriteFeatures(writer, "updates", request.Updates);
        WriteDeletes(writer, request.Deletes);
        writer.WriteBoolean("rollbackOnFailure", request.RollbackOnFailure);
        writer.WriteBoolean("useGlobalIds", request.UseGlobalIds);
        writer.WriteBoolean("returnEditMoment", request.ReturnEditMoment);
        writer.WriteBoolean("async", request.Async);
        writer.WriteBoolean("useUniqueIds", request.UseUniqueIds);
        writer.WriteString("inSR", request.InSr);
        writer.WriteString("gdbVersion", request.GdbVersion);
        writer.WriteString("editsUploadId", request.EditsUploadId);
        writer.WriteString("editsUploadFormat", request.EditsUploadFormat);
        writer.WritePropertyName("datumTransformation");
        WriteValue(writer, request.DatumTransformation);
        writer.WritePropertyName("attachments");
        WriteValue(writer, request.Attachments);
        writer.WritePropertyName("assetMaps");
        WriteValue(writer, request.AssetMaps);
        writer.WriteEndObject();
    }

    private static void WriteFeatures(Utf8JsonWriter writer, string name, GeoServicesFeature[]? features)
    {
        writer.WriteStartArray(name);
        foreach (var feature in features ?? [])
        {
            if (feature is null)
            {
                writer.WriteNullValue();
                continue;
            }

            writer.WriteStartObject();
            writer.WritePropertyName("attributes");
            WriteValue(writer, feature.Attributes);
            WriteGeometry(writer, "geometry", feature.Geometry);
            WriteGeometry(writer, "centroid", feature.Centroid);
            writer.WriteBoolean("clearGeometry", feature.ClearGeometry);
            writer.WriteBoolean("replaceAttributes", feature.ReplaceAttributes);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteGeometry(Utf8JsonWriter writer, string name, GeoServicesGeometry? geometry)
    {
        writer.WritePropertyName(name);
        if (geometry is null)
        {
            writer.WriteNullValue();
            return;
        }

        JsonSerializer.Serialize(writer, geometry, GeometryContext.GeoServicesGeometry);
    }

    // An object id is the same delete whether it arrives as a number or as a string.
    private static void WriteDeletes(Utf8JsonWriter writer, object[]? deletes)
    {
        writer.WriteStartArray("deletes");
        foreach (var delete in deletes ?? [])
        {
            if (FeatureServerValueParser.TryConvertToLong(delete, out var objectId))
            {
                writer.WriteNumberValue(objectId);
            }
            else
            {
                WriteValue(writer, delete);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            case JsonDocument document:
                document.RootElement.WriteTo(writer);
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case IDictionary dictionary:
                WriteDictionary(writer, dictionary);
                break;
            case IEnumerable items:
                WriteArray(writer, items);
                break;
            default:
                writer.WriteStringValue(string.Concat(
                    value.GetType().FullName,
                    ":",
                    Convert.ToString(value, CultureInfo.InvariantCulture)));
                break;
        }
    }

    // Key order is kept: when an attribute name repeats in another case, the first one is the one applied.
    private static void WriteDictionary(Utf8JsonWriter writer, IDictionary dictionary)
    {
        writer.WriteStartObject();
        foreach (var key in dictionary.Keys)
        {
            writer.WritePropertyName(Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty);
            WriteValue(writer, dictionary[key]);
        }

        writer.WriteEndObject();
    }

    private static void WriteArray(Utf8JsonWriter writer, IEnumerable items)
    {
        writer.WriteStartArray();
        foreach (var item in items)
        {
            WriteValue(writer, item);
        }

        writer.WriteEndArray();
    }
}
