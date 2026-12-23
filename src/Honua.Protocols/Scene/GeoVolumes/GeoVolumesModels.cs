// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Scene.GeoVolumes;

internal sealed record GeoVolumeCollection
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("collectionType")]
    public string CollectionType { get; init; } = "3d-container";

    [JsonPropertyName("extent")]
    public required Extent Extent { get; init; }

    [JsonPropertyName("crs")]
    public required ImmutableArray<string> Crs { get; init; }

    [JsonPropertyName("links")]
    public required ImmutableArray<Link> Links { get; init; }
}

internal sealed record GeoVolumeCollections
{
    [JsonPropertyName("collections")]
    public required ImmutableArray<GeoVolumeCollection> Collections { get; init; }

    [JsonPropertyName("links")]
    public required ImmutableArray<Link> Links { get; init; }

    [JsonPropertyName("numberMatched")]
    public required int NumberMatched { get; init; }

    [JsonPropertyName("numberReturned")]
    public required int NumberReturned { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LandingPage))]
[JsonSerializable(typeof(ConformanceDeclaration))]
[JsonSerializable(typeof(GeoVolumeCollection))]
[JsonSerializable(typeof(GeoVolumeCollections))]
internal sealed partial class GeoVolumesJsonContext : JsonSerializerContext
{
}
