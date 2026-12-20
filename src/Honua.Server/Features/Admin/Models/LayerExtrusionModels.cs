// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin.Models;

internal sealed record LayerExtrusionUpdateRequest
{
    public MetadataV2ExtrusionInfo? Extrusion { get; init; }
    public bool ClearExtrusion { get; init; }

    [JsonPropertyName("symbology3D")]
    public LayerSymbology3DDocument? Symbology3D { get; init; }

    [JsonPropertyName("clearSymbology3D")]
    public bool ClearSymbology3D { get; init; }
}

internal sealed record LayerExtrusionResponse
{
    public int StorageLayerId { get; init; }
    public MetadataV2ExtrusionInfo? Extrusion { get; init; }

    [JsonPropertyName("symbology3D")]
    public LayerSymbology3DDocument? Symbology3D { get; init; }
}

internal sealed record LayerSymbology3DDocument
{
    public LayerRgbColor? DefaultColor { get; init; }
    public double? DefaultOpacity { get; init; }
    public IReadOnlyList<LayerSymbology3DRuleDocument?>? Rules { get; init; }
}

internal sealed record LayerSymbology3DRuleDocument
{
    public string? Attribute { get; init; }
    public string? Comparison { get; init; }

    [JsonConverter(typeof(JsonScalarTextConverter))]
    public string? Value { get; init; }

    public LayerRgbColor? Color { get; init; }
    public double? Opacity { get; init; }
    public bool? Visible { get; init; }
}

internal sealed record LayerRgbColor
{
    public required int Red { get; init; }
    public required int Green { get; init; }
    public required int Blue { get; init; }
}

// A rule's value is stored as text. Booleans use .NET's spelling, which is how the symbology resolver renders a
// feature's boolean attribute before comparing it.
internal sealed class JsonScalarTextConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan),
            JsonTokenType.True => bool.TrueString,
            JsonTokenType.False => bool.FalseString,
            _ => throw new JsonException("The value must be a string, a number or a boolean.")
        };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        => writer.WriteStringValue(value);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LayerExtrusionUpdateRequest))]
[JsonSerializable(typeof(ApiResponse<LayerExtrusionResponse>))]
internal sealed partial class LayerExtrusionJsonContext : JsonSerializerContext;
