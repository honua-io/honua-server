// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Protocols.Ogc.Api.Features.Services;

// Helpers for RFC 7396 merge-patch updates that keep untouched numbers out of
// .NET double/Int64 round-trips and write only the properties the patch changed.
internal static class OgcPatchPayloadHelpers
{
    public static FeatureEditBatch OnlyPatchChanges(FeatureEditBatch batch, OgcFeaturesPatchChange? patch)
        => patch is null
            ? batch
            : batch with
            {
                Updates = [.. batch.Updates.Select(update => update with
                {
                    Attributes = update.Attributes
                        .Where(attribute => patch.NamedProperties.Contains(attribute.Key) ||
                            !patch.Snapshot.Attributes.TryGetValue(attribute.Key, out var previous) ||
                            !Equals(previous, attribute.Value))
                        .ToImmutableDictionary(StringComparer.OrdinalIgnoreCase),
                    PreserveOmittedMaskedAttributes = true,
                    PreserveOmittedGeometry = !patch.NamesGeometry
                })]
            };

    // A number outside the Int64 range stays JSON text, because a double would round it.
    public static object? ReadMember(JsonElement value)
        => value.ValueKind is JsonValueKind.Object or JsonValueKind.Array ||
            (value.ValueKind == JsonValueKind.Number && !value.TryGetInt64(out _))
                ? value.Clone()
                : JsonElementConverter.ConvertToObject(value);

    public static JsonElement ToJsonElement(IReadOnlyDictionary<string, object?> value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteJsonValue(writer, value);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void WriteJsonValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            case IReadOnlyDictionary<string, object?> dict:
                writer.WriteStartObject();
                foreach (var (key, item) in dict)
                {
                    writer.WritePropertyName(key);
                    WriteJsonValue(writer, item);
                }
                writer.WriteEndObject();
                break;
            case IEnumerable<object?> list when value is not string:
                writer.WriteStartArray();
                foreach (var item in list)
                {
                    WriteJsonValue(writer, item);
                }
                writer.WriteEndArray();
                break;
            default:
                OgcFeaturesQueryHandler.WriteDirectValue(writer, value);
                break;
        }
    }
}
