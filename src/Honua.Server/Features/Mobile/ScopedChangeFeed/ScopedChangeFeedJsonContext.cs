// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Server.Features.Mobile.ScopedChangeFeed;

internal sealed record ScopedChangeFeedApiResponse
{
    public required string Status { get; init; }
    public required IReadOnlyList<ScopedChangeFeedApiEntry> Entries { get; init; }
    public string? NextCursor { get; init; }
    public bool HasMore { get; init; }
    public long ThroughGeneration { get; init; }
    public long ResyncFloorGeneration { get; init; }
}

internal sealed record ScopedChangeFeedApiEntry
{
    public required long ObjectId { get; init; }
    public required long Generation { get; init; }
    public required string Kind { get; init; }
    public string? TombstoneReason { get; init; }
    public JsonElement? Geometry { get; init; }
    public JsonElement? Attributes { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ScopedChangeFeedApiResponse))]
[JsonSerializable(typeof(ScopedChangeFeedApiEntry))]
[JsonSerializable(typeof(IReadOnlyList<ScopedChangeFeedApiEntry>))]
internal sealed partial class ScopedChangeFeedJsonContext : JsonSerializerContext
{
}
