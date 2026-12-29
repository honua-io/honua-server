// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Core.Features.Geoprocessing.Raster;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowOutOfOrderMetadataProperties = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(RasterOutputDescriptor))]
[JsonSerializable(typeof(StagedObjectRasterOutputDescriptor))]
[JsonSerializable(typeof(PostgisRasterOutputDescriptor))]
[JsonSerializable(typeof(InlineRasterOutputDescriptor))]
[JsonSerializable(typeof(RasterContentIdentity))]
[JsonSerializable(typeof(RasterChecksum))]
[JsonSerializable(typeof(RasterOutputGridSummary))]
[JsonSerializable(typeof(RasterOutputLineage))]
[JsonSerializable(typeof(RasterSourcePixelScale))]
public sealed partial class RasterOutputJsonContext : JsonSerializerContext
{
}

public static class RasterOutputJson
{
    public static string Serialize(RasterOutputDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return JsonSerializer.Serialize(descriptor, RasterOutputJsonContext.Default.RasterOutputDescriptor);
    }

    public static RasterOutputDescriptor Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var parsed = JsonSerializer.Deserialize(json, RasterOutputJsonContext.Default.RasterOutputDescriptor)
            ?? throw new JsonException("Raster output descriptor cannot be null.");
        if (!IsSupportedVersion(parsed))
        {
            throw new JsonException($"Unsupported raster output contract version '{parsed.OutputContractVersion}'.");
        }

        return parsed;
    }

    public static bool LooksLikeDescriptor(string? artifactReference)
    {
        if (string.IsNullOrWhiteSpace(artifactReference))
        {
            return false;
        }

        var trimmed = artifactReference.AsSpan().TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '{')
        {
            return false;
        }

        return HasTopLevelOutputType(Encoding.UTF8.GetBytes(trimmed.ToString()));
    }

    private static bool HasTopLevelOutputType(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName
                    && reader.CurrentDepth == 1
                    && reader.ValueTextEquals("outputType"u8))
                {
                    return true;
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    public static bool TryDeserialize(
        string? artifactReference,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RasterOutputDescriptor? descriptor)
    {
        descriptor = null;
        if (!LooksLikeDescriptor(artifactReference))
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(
                artifactReference!, RasterOutputJsonContext.Default.RasterOutputDescriptor);
            if (parsed is null || !IsSupportedVersion(parsed))
            {
                return false;
            }

            descriptor = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsSupportedVersion(RasterOutputDescriptor descriptor)
        => descriptor.OutputContractVersion >= RasterOutputContract.MinimumSupportedVersion
            && descriptor.OutputContractVersion <= RasterOutputContract.CurrentVersion;
}
